using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>
/// 同步核心：把某个角色目录里文件的内容写进其他所有角色目录。
///
/// 落盘方式刻意跟随客户端的做法——写临时文件后用 File.Replace 一次替换，
/// 保证任何时刻目标位置都是一个完整的文件；替换同时产出备份。
/// 只用复制，不建任何硬链接/符号链接：客户端每次保存都会新建 .DAT 再改名，
/// inode 会变，链接方案必然静默失效。
///
/// 所有文件 IO 都跑在后台线程，界面线程只负责投递请求。
/// </summary>
internal sealed class FileSyncService : IDisposable
{
    /// <summary>写目标文件时使用的中间文件后缀。</summary>
    public const string TempSuffix = ".__datasync";

    private const string PendingWriteMarker = ".new.";
    private const int StabilityQuietMilliseconds = 2000;
    private const int StabilityTimeoutSeconds = 25;

    /// <summary>
    /// 登出后先静置这么久再抢写。实测客户端在登出事件之后 10 毫秒内就把整轮存档写完了
    /// （14:13:30.038 收到登出、.045~.051 七个文件全部落盘），150 毫秒足够让文件句柄释放。
    /// </summary>
    private const int LogoutSettleDelayMilliseconds = 150;

    /// <summary>登出补同步的静默窗口。比常规的 2 秒短得多，因为退出流程只留给我们约两秒。</summary>
    private const int LogoutQuietMilliseconds = 400;

    /// <summary>登出补同步的最长等待。超过就按当前内容同步，不能把时间浪费在等一个即将结束的进程上。</summary>
    private const int LogoutStabilityTimeoutSeconds = 6;

    private const string LogoutReason = "登出同步";
    private const string LogoutFollowUpReason = "登出补同步";

    private readonly Configuration _config;
    private readonly CharacterFolderService _folders;
    private readonly CharacterRegistry _registry;
    private readonly SyncStateStore _state;
    private readonly SyncLog _log;
    private readonly IPluginLog _pluginLog;

    /// <summary>实时监听触发的变化（需要合并窗口）。</summary>
    private readonly Channel<string> _changes = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    /// <summary>手动同步、登出同步等一次性请求，不做合并。</summary>
    private readonly ConcurrentQueue<SyncRequest> _requests = new();

    private readonly ConcurrentQueue<CharacterFolder> _catchUpQueue = new();
    private readonly ConcurrentQueue<PullRequest> _pullQueue = new();
    private readonly object _syncGate = new();

    private CancellationTokenSource? _cts;
    private Task? _worker;
    private string? _lastRefusedCharacter;

    /// <summary>
    /// 关闭阶段的停止信号。后台线程里的等待循环全都是 Thread.Sleep，
    /// 不响应 CancellationToken，必须靠这个标志让它们立刻退出，
    /// 否则 Dispose 会卡在 _worker.Wait 上和"游戏退出"抢时间。
    /// </summary>
    private volatile bool _stopping;

    public FileSyncService(
        Configuration config,
        CharacterFolderService folders,
        CharacterRegistry registry,
        SyncStateStore state,
        SyncLog log,
        IPluginLog pluginLog)
    {
        _config = config;
        _folders = folders;
        _registry = registry;
        _state = state;
        _log = log;
        _pluginLog = pluginLog;
    }

    /// <summary>最近一次同步的简要结果，供界面显示。</summary>
    public string? LastSummary { get; private set; }

    private string BackupRoot => Path.Combine(_folders.BaseDirectory ?? string.Empty, "_FfxivDataSync", "backup");

    public void Start()
    {
        if (_worker is not null)
        {
            return;
        }

        _stopping = false;
        _cts = new CancellationTokenSource();
        _worker = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Stop()
    {
        _stopping = true;
        _cts?.Cancel();
        try
        {
            // 卸载阶段不能让游戏等太久：写入本身是原子的，进程在这里被掐断也不会留下半截文件。
            _worker?.Wait(TimeSpan.FromMilliseconds(1500));
        }
        catch (AggregateException)
        {
            // 关闭阶段的异常无需处理。
        }

        _worker = null;
        _cts?.Dispose();
        _cts = null;
    }

    /// <summary>实时监听模式下，文件写完（.new.* 改名成正式名）后入队。</summary>
    public void NotifyChanged(string fileName)
    {
        if (_config.Mode != SyncTriggerMode.LiveWatch || !_config.RulesReviewed)
        {
            return;
        }

        _changes.Writer.TryWrite(fileName);
    }

    /// <summary>手动同步：把指定角色目录下所有已启用的文件广播一遍。</summary>
    public void SyncAll(CharacterFolder source, string reason = "手动同步")
    {
        if (!_registry.IsEligibleSource(source))
        {
            _log.Warn($"{source.Name} 还不具备同步来源资格（新建/重建的存档），已拒绝把它的改动同步给其他角色");
            return;
        }

        _requests.Enqueue(new SyncRequest(source, null, reason, WaitForStable: false));
    }

    /// <summary>手动同步单个文件。</summary>
    public void SyncFile(CharacterFolder source, string fileName) =>
        _requests.Enqueue(new SyncRequest(source, fileName, "手动同步", WaitForStable: false));

    /// <summary>
    /// 登出同步：客户端退出角色时才开始写存档，而且会在十几毫秒内连写七八个文件。
    ///
    /// 这里刻意拆成两段，原因是退出流程的寿命极短（实测从登出事件到进程消失只有约两秒）：
    ///   ① 150 毫秒后立刻同步一次——不等稳定，抢在进程结束之前把内容写出去；
    ///   ② 再补一次带短稳定窗口的同步——用来纠正第①次可能读到的中间态。
    /// 两段都只对指纹有差异的文件动手，第二次大概率全部跳过，代价是几十毫秒的哈希。
    /// </summary>
    public void QueueLogoutSync(CharacterFolder source)
    {
        if (!_config.RulesReviewed)
        {
            _log.Info("尚未确认同步清单，跳过登出同步");
            return;
        }

        if (!_registry.IsEligibleSource(source))
        {
            _log.Warn($"{source.Name} 不具备同步来源资格（新建/重建的存档），登出时不同步它的默认配置");
            return;
        }

        _requests.Enqueue(new SyncRequest(
            source,
            null,
            LogoutReason,
            WaitForStable: false,
            DelayMilliseconds: LogoutSettleDelayMilliseconds));

        _requests.Enqueue(new SyncRequest(
            source,
            null,
            LogoutFollowUpReason,
            WaitForStable: true,
            QuietMilliseconds: LogoutQuietMilliseconds));
    }

    /// <summary>
    /// 定向拷入：把 <paramref name="source"/> 的文件写进 <paramref name="target"/>。
    ///
    /// 用的是"拉"的方向，专门解决两种情况：
    ///   1. 新角色首次登录只有系统默认值，需要从老角色初始化；
    ///   2. 目标角色正处在登录界面（客户端没占着文件），写进去下次登录直接生效。
    /// 目标角色必须是未登录状态，否则客户端内存里的旧配置会在下次保存时把我们写的内容覆盖。
    ///
    /// <paramref name="copyAll"/> 为 true 时不看勾选清单，把源目录里所有存档文件都拷过去。
    /// 这是给"全新角色连界面布局、热键栏都是空的"准备的：那种情况下只拷勾选项，
    /// 目标角色会保留系统默认的套装和物品栏，反而不成套。
    /// </summary>
    public void PullFrom(CharacterFolder source, CharacterFolder target, bool copyAll = false)
    {
        if (string.Equals(source.Name, target.Name, StringComparison.OrdinalIgnoreCase))
        {
            _log.Warn("来源和目标不能是同一个角色");
            return;
        }

        _pullQueue.Enqueue(new PullRequest(source, target, copyAll));
    }

    /// <summary>登录补同步：比对指纹，发现插件没看着期间变过的文件就广播一次。</summary>
    public void QueueCatchUp(CharacterFolder folder) => _catchUpQueue.Enqueue(folder);

    private async Task RunAsync(CancellationToken token)
    {
        var pending = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        while (!token.IsCancellationRequested)
        {
            var debounce = Math.Max(100, _config.DebounceMilliseconds);

            while (_changes.Reader.TryRead(out var name))
            {
                pending[name] = Environment.TickCount64 + debounce;
            }

            while (_requests.TryDequeue(out var request))
            {
                Execute(request);
                _state.Flush();
            }

            while (_catchUpQueue.TryDequeue(out var folder))
            {
                RunCatchUp(folder);
                _state.Flush();
            }

            while (_pullQueue.TryDequeue(out var pull))
            {
                ExecutePull(pull);
                _state.Flush();
            }

            if (pending.Count > 0)
            {
                var now = Environment.TickCount64;
                List<string>? due = null;

                foreach (var pair in pending)
                {
                    if (pair.Value <= now)
                    {
                        (due ??= []).Add(pair.Key);
                    }
                }

                if (due is not null)
                {
                    foreach (var name in due)
                    {
                        pending.Remove(name);

                        var current = _folders.Current;
                        if (current is not null)
                        {
                            if (_registry.IsEligibleSource(current))
                            {
                                _lastRefusedCharacter = null;
                                BroadcastFile(current, name, "文件变化");
                            }
                            else if (!string.Equals(_lastRefusedCharacter, current.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                _lastRefusedCharacter = current.Name;
                                _log.Warn(
                                    $"{current.Name} 不具备同步来源资格（新建或重建的存档），它的写入不会广播出去；" +
                                    "如果确认要把它当作来源，请在窗口里标记，或先用其他角色拷入一次。");
                            }
                        }
                    }

                    _state.Flush();
                }
            }

            try
            {
                await Task.Delay(80, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Execute(SyncRequest request)
    {
        // 登出同步是唯一有可能撞上进程结束的路径，进出各留一条记录，
        // 才能区分"压根没排上队"和"排上队但被掐断"。
        // 登出相关请求是唯一有可能撞上进程结束的路径，进出各留一条记录，
        // 才能区分"压根没排上队"和"排上队但被掐断"。
        var traced = request.Reason.StartsWith("登出", StringComparison.Ordinal);
        var watch = traced ? System.Diagnostics.Stopwatch.StartNew() : null;
        if (traced)
        {
            Trace($"{request.Reason}开始：{request.Source.Name}");
        }

        if (request.DelayMilliseconds > 0)
        {
            // 等客户端把这一轮存档的句柄放掉，再按内容去比对。
            SleepInterruptible(request.DelayMilliseconds);
        }

        if (request.WaitForStable)
        {
            var quiet = request.QuietMilliseconds > 0 ? request.QuietMilliseconds : StabilityQuietMilliseconds;
            WaitForStable(request.Source, quiet, traced ? LogoutStabilityTimeoutSeconds : StabilityTimeoutSeconds);
            if (traced)
            {
                Trace($"{request.Reason}等待目录稳定结束，耗时 {watch!.ElapsedMilliseconds}ms");
            }
        }

        if (!Directory.Exists(request.Source.Directory))
        {
            _log.Warn($"{request.Source.Name} 目录已不存在，跳过{request.Reason}");
            return;
        }

        if (request.FileName is { } fileName)
        {
            BroadcastFile(request.Source, fileName, request.Reason);
            if (traced)
            {
                Trace($"{request.Reason}完成：{request.Source.Name} / {fileName}，总耗时 {watch!.ElapsedMilliseconds}ms");
            }

            return;
        }

        var count = 0;
        foreach (var name in _folders.GetSyncableFileNames(request.Source))
        {
            if (!_config.IsSyncEnabled(name))
            {
                continue;
            }

            BroadcastFile(request.Source, name, request.Reason);
            count++;
        }

        if (count == 0)
        {
            _log.Info($"{request.Reason}：没有已勾选的文件");
        }

        if (traced)
        {
            Trace($"{request.Reason}完成：{request.Source.Name}，处理 {count} 个文件，总耗时 {watch!.ElapsedMilliseconds}ms");
        }
    }

    private void RunCatchUp(CharacterFolder folder)
    {
        var current = _folders.Current;
        if (current is null || !string.Equals(current.Name, folder.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!_config.RulesReviewed)
        {
            // 首次使用：只建立基线，什么都不同步，等用户确认清单。
            RecordBaseline(current);
            return;
        }

        if (!_registry.IsEligibleSource(current))
        {
            // 新角色/重建角色：只记基线，绝不把它的默认配置推给老角色。
            RecordBaseline(current);
            _log.Warn($"{current.Name} 不具备同步来源资格，登录时只记录基线不同步；需要它的配置请用「定向拷入」初始化");
            return;
        }

        var changed = 0;

        foreach (var name in _folders.GetSyncableFileNames(current))
        {
            if (!_config.IsSyncEnabled(name))
            {
                continue;
            }

            var path = Path.Combine(current.Directory, name);
            var fingerprint = FileFingerprint.Create(path);
            if (!fingerprint.IsValid)
            {
                continue;
            }

            var stored = _state.Get(current.Name, name);
            if (stored is null)
            {
                // 第一次见到这个文件，只记基线。这样"刚勾上开关就登录"不会把整套配置刷出去。
                _state.Set(current.Name, name, fingerprint);
                continue;
            }

            if (stored.Value == fingerprint)
            {
                continue;
            }

            changed++;
            BroadcastCore(current, name, fingerprint, "登录补同步");
        }

        if (changed > 0)
        {
            _log.Info($"登录补同步完成，共 {changed} 个文件");
        }
    }

    private void RecordBaseline(CharacterFolder folder)
    {
        foreach (var name in _folders.GetSyncableFileNames(folder))
        {
            if (!_config.IsSyncEnabled(name))
            {
                continue;
            }

            var fingerprint = FileFingerprint.Create(Path.Combine(folder.Directory, name));
            if (fingerprint.IsValid)
            {
                _state.Set(folder.Name, name, fingerprint);
            }
        }
    }

    /// <summary>执行定向拷入：源 → 目标，单向覆盖，不动其他角色。</summary>
    private void ExecutePull(PullRequest request)
    {
        var source = request.Source;
        var target = request.Target;

        if (!Directory.Exists(source.Directory) || !Directory.Exists(target.Directory))
        {
            _log.Error($"定向拷入失败：{source.Name} 或 {target.Name} 目录不存在");
            return;
        }

        var running = _folders.Current;
        if (running is not null && string.Equals(running.Name, target.Name, StringComparison.OrdinalIgnoreCase))
        {
            _log.Error($"{target.Name} 正在登录中，客户端内存里还是旧配置，写盘会被它的下次保存覆盖；请先退出到登录界面再拷入");
            return;
        }

        if (!_registry.IsEligibleSource(source))
        {
            _log.Warn($"来源 {source.Name} 不具备同步来源资格，请先确认它是一套完整的配置");
            return;
        }

        int written = 0, failed = 0;

        foreach (var name in _folders.GetSyncableFileNames(source))
        {
            // 全部文件模式不看勾选清单：全新角色连界面布局、热键栏都是默认值，只拷勾选项会拼不成一套。
            if (!request.CopyAll && !_config.IsSyncEnabled(name))
            {
                continue;
            }

            var sourcePath = Path.Combine(source.Directory, name);
            var fingerprint = FileFingerprint.Create(sourcePath);
            if (!fingerprint.IsValid)
            {
                continue;
            }

            try
            {
                WriteAtomic(sourcePath, Path.Combine(target.Directory, name), target, name);
                _state.Set(target.Name, name, fingerprint);
                written++;
            }
            catch (IOException ex)
            {
                failed++;
                _log.Warn($"拷入 {target.Name}\\{name} 失败：{ex.Message}");
            }
            catch (UnauthorizedAccessException)
            {
                failed++;
                _log.Warn($"拷入 {target.Name}\\{name} 失败：无权限");
            }
        }

        if (written > 0)
        {
            // 拷入完整配置之后，这个角色就和老角色一样了，可以正常作为来源。
            _registry.MarkEligible(target);
        }

        LastSummary = request.CopyAll
            ? $"定向拷入（全部文件）{source.Name} → {target.Name}：写入 {written}，失败 {failed}"
            : $"定向拷入 {source.Name} → {target.Name}：写入 {written}，失败 {failed}";
        _log.Info(LastSummary);
    }

    /// <summary>
    /// 退出游戏时的尽力同步：同步执行、预算有限，只处理指纹确实有差异的文件。
    ///
    /// 这条路径跑在插件卸载阶段（客户端正在关闭进程），所以：
    ///   · 不做稳定性等待，等不起；
    ///   · 一旦发现目录里还有 .new.* 中间文件，说明客户端这一轮保存没结束，直接放弃，
    ///     把活儿留给下次登录的补同步（读到旧版也比读到默认值强，且指纹比对会纠正）；
    ///   · 写入仍是写临时文件再原子替换，进程就算被掐断，目标文件也不会是半截。
    /// 崩溃或被结束进程时 Dalumud 不会走卸载流程，这个方法根本不会被调用。
    /// </summary>
    public string SyncOnShutdown(CharacterFolder source)
    {
        if (!_config.SyncOnShutdown)
        {
            return Trace("未启用退出同步");
        }

        if (!_config.RulesReviewed)
        {
            return Trace("同步清单未确认，跳过");
        }

        if (!_registry.IsEligibleSource(source))
        {
            return Trace($"{source.Name} 无来源资格，跳过");
        }

        if (!Directory.Exists(source.Directory))
        {
            return Trace($"目录不存在：{source.Directory}");
        }

        if (BuildSignature(source).PendingWrite)
        {
            _log.Warn("退出时客户端仍在写存档，本次不写入，交给下次登录补同步");
            return Trace($"{source.Name} 目录里还有 .new.* 残留，判定客户端仍在写盘，跳过");
        }

        var budget = Math.Max(100, _config.ShutdownBudgetMilliseconds);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int written = 0, skipped = 0, failed = 0;
        var aborted = false;
        var details = new List<string>();
        var targetCount = 0;

        lock (_syncGate)
        {
            var targets = _folders.ResolveTargets(source);
            targetCount = targets.Count;

            // 小文件优先：预算万一不够，至少把体积小、结构关键的配置先写完。
            var names = _folders.GetSyncableFileNames(source)
                .OrderBy(name => SafeFileSize(Path.Combine(source.Directory, name)))
                .ToList();

            foreach (var name in names)
            {
                if (!_config.IsSyncEnabled(name))
                {
                    continue;
                }

                if (watch.ElapsedMilliseconds > budget)
                {
                    aborted = true;
                    details.Add($"{name}: 超出预算未处理");
                    break;
                }

                var sourcePath = Path.Combine(source.Directory, name);
                var fingerprint = FileFingerprint.Create(sourcePath);
                if (!fingerprint.IsValid)
                {
                    details.Add($"{name}: 源文件读不出指纹，跳过");
                    continue;
                }

                int fileWritten = 0, fileSkipped = 0, fileFailed = 0;

                foreach (var target in targets)
                {
                    if (watch.ElapsedMilliseconds > budget)
                    {
                        aborted = true;
                        break;
                    }

                    if (FileFingerprint.Create(Path.Combine(target.Directory, name)) == fingerprint)
                    {
                        skipped++;
                        fileSkipped++;
                        continue;
                    }

                    try
                    {
                        WriteAtomic(sourcePath, Path.Combine(target.Directory, name), target, name);
                        _state.Set(target.Name, name, fingerprint);
                        written++;
                        fileWritten++;
                    }
                    catch (IOException)
                    {
                        failed++;
                        fileFailed++;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        failed++;
                        fileFailed++;
                    }
                }

                details.Add($"{name}: 写 {fileWritten}、跳 {fileSkipped}、失败 {fileFailed}");

                if (aborted)
                {
                    break;
                }

                _state.Set(source.Name, name, fingerprint);
            }
        }

        watch.Stop();
        var suffix = aborted ? "，超出预算已中止" : string.Empty;
        var summary = $"退出同步写入 {written}、相同跳过 {skipped}、失败 {failed}，耗时 {watch.ElapsedMilliseconds}ms{suffix}";

        if (written > 0 || failed > 0 || aborted)
        {
            _log.Info(summary);
        }

        return Trace($"{source.Name} 共 {targetCount} 个目标 → {summary}；" + string.Join("；", details));
    }

    /// <summary>
    /// 退出阶段的界面日志与卫月日志都可能来不及落盘，这里单独追加一份明细到存档目录，
    /// 事后可以据此判断「客户端写完没有」「插件写了哪些文件」「是不是被预算截断」。
    /// </summary>
    private string Trace(string message)
    {
        ShutdownTrace.Write(_folders.BaseDirectory, message);
        return message;
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return long.MaxValue;
        }
        catch (UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    /// <summary>供退出流程记录一条诊断信息：目标目录里的存档最后一次保存距今多久。</summary>
    public string DescribeShutdownContext(CharacterFolder source)
    {
        try
        {
            var addon = Path.Combine(source.Directory, "ADDON.DAT");
            if (!File.Exists(addon))
            {
                return $"{source.Name} 无 ADDON.DAT";
            }

            // 客户端每次保存都是新建文件，所以创建时间＝最后一次写盘时刻。
            var lastSave = File.GetCreationTimeUtc(addon);
            var age = (DateTime.UtcNow - lastSave).TotalMilliseconds;
            var pending = BuildSignature(source).PendingWrite ? "有 .new.* 残留" : "无 .new.* 残留";
            return $"{source.Name} 最后保存于 {lastSave.ToLocalTime():HH:mm:ss.fff}，距现在 {age:0}ms，{pending}";
        }
        catch (IOException)
        {
            return "读取存档时间失败";
        }
        catch (UnauthorizedAccessException)
        {
            return "读取存档时间无权限";
        }
    }

    private void BroadcastFile(CharacterFolder source, string fileName, string reason)
    {
        if (!_config.IsSyncEnabled(fileName))
        {
            return;
        }

        var path = Path.Combine(source.Directory, fileName);
        var fingerprint = FileFingerprint.Create(path);
        if (!fingerprint.IsValid)
        {
            // 文件正在被写或刚被删，丢掉这次事件，等下一次。
            return;
        }

        BroadcastCore(source, fileName, fingerprint, reason);
    }

    private void BroadcastCore(
        CharacterFolder source,
        string fileName,
        FileFingerprint fingerprint,
        string reason)
    {
        var sourcePath = Path.Combine(source.Directory, fileName);
        if (!File.Exists(sourcePath))
        {
            return;
        }

        lock (_syncGate)
        {
            var targets = _folders.ResolveTargets(source);
            int written = 0, skipped = 0, failed = 0;

            foreach (var target in targets)
            {
                var targetPath = Path.Combine(target.Directory, fileName);

                if (FileFingerprint.Create(targetPath) == fingerprint)
                {
                    _state.Set(target.Name, fileName, fingerprint);
                    skipped++;
                    continue;
                }

                try
                {
                    WriteAtomic(sourcePath, targetPath, target, fileName);
                    _state.Set(target.Name, fileName, fingerprint);
                    written++;
                }
                catch (IOException ex)
                {
                    failed++;
                    _pluginLog.Warning(ex, $"[FF14DataAysnc] 写入失败 {target.Name}\\{fileName}");
                    _log.Warn($"{target.Name} 写入失败：{ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    failed++;
                    _pluginLog.Warning(ex, $"[FF14DataAysnc] 无权限写入 {target.Name}\\{fileName}");
                    _log.Warn($"{target.Name} 无权限写入");
                }
            }

            _state.Set(source.Name, fileName, fingerprint);
            LastSummary = $"{fileName}（{reason}）写入 {written}，相同跳过 {skipped}，失败 {failed}";

            if (written > 0 || failed > 0)
            {
                _log.Info($"{fileName}（{reason}）→ 写入 {written}，跳过 {skipped}，失败 {failed}");
            }
        }
    }

    /// <summary>写临时文件再原子替换，避免目标位置出现半截文件。</summary>
    private void WriteAtomic(string sourcePath, string targetPath, CharacterFolder target, string fileName)
    {
        var tempPath = Path.Combine(target.Directory, fileName + TempSuffix);

        try
        {
            using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var temp = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(temp);
            }

            if (!File.Exists(targetPath))
            {
                File.Move(tempPath, targetPath);
                return;
            }

            string? backupPath = null;
            if (_config.BackupBeforeOverwrite)
            {
                var backupDirectory = Path.Combine(BackupRoot, target.Name);
                Directory.CreateDirectory(backupDirectory);
                backupPath = Path.Combine(backupDirectory, fileName);
            }

            File.Replace(tempPath, targetPath, backupPath, ignoreMetadataErrors: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // 清理失败不影响主流程，下次写入会覆盖。
                }
            }
        }
    }

    /// <summary>
    /// 等目录稳定：只要还存在 .new.* 中间文件，或时间戳还在变，就继续等。
    /// 用于登出这种"客户端正在批量写盘"的场景。
    /// </summary>
    private void WaitForStable(CharacterFolder folder, int quietMilliseconds, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var lastSignature = string.Empty;
        var quietSince = DateTime.UtcNow;

        while (!_stopping && DateTime.UtcNow < deadline)
        {
            var (signature, pendingWrite) = BuildSignature(folder);

            if (pendingWrite)
            {
                // 中间文件还在，说明这一轮保存没结束。
                quietSince = DateTime.UtcNow;
            }
            else if (!string.Equals(signature, lastSignature, StringComparison.Ordinal))
            {
                lastSignature = signature;
                quietSince = DateTime.UtcNow;
            }
            else if ((DateTime.UtcNow - quietSince).TotalMilliseconds >= quietMilliseconds)
            {
                return;
            }

            SleepInterruptible(100);
        }

        if (!_stopping)
        {
            _log.Warn($"{folder.Name} 在 {timeoutSeconds} 秒内没有稳定，仍按当前内容同步");
        }
    }

    /// <summary>分片睡眠，关闭信号一到就立刻返回。</summary>
    private void SleepInterruptible(int milliseconds)
    {
        var remaining = milliseconds;
        while (!_stopping && remaining > 0)
        {
            var slice = Math.Min(50, remaining);
            Thread.Sleep(slice);
            remaining -= slice;
        }
    }

    private static (string Signature, bool PendingWrite) BuildSignature(CharacterFolder folder)
    {
        var builder = new StringBuilder();
        var pending = false;

        try
        {
            foreach (var path in Directory.EnumerateFiles(folder.Directory).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(path);
                if (name.Contains(PendingWriteMarker, StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    pending = true;
                    continue;
                }

                var info = new FileInfo(path);
                builder.Append(name).Append('|').Append(info.Length).Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
        }
        catch (IOException)
        {
            pending = true;
        }
        catch (UnauthorizedAccessException)
        {
            pending = true;
        }

        return (builder.ToString(), pending);
    }

    public void Dispose()
    {
        Stop();
        _state.Flush();
    }

    private readonly record struct SyncRequest(
        CharacterFolder Source,
        string? FileName,
        string Reason,
        bool WaitForStable,
        int DelayMilliseconds = 0,
        int QuietMilliseconds = 0);

    private readonly record struct PullRequest(CharacterFolder Source, CharacterFolder Target, bool CopyAll);
}
