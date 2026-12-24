using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FF14DataAysnc.Model;
using FF14DataAysnc.Services;
using FF14DataAysnc.UI;

namespace FF14DataAysnc;

public sealed class Plugin : IDalamudPlugin
{
    private const string PrimaryCommand = "/ds";

    /// <summary>登出后继续监听一段时间，因为客户端回登录界面时才真正开始写存档。</summary>
    private static readonly TimeSpan LogoutWatchGrace = TimeSpan.FromSeconds(30);

    private readonly Configuration _config;
    private readonly SaveDirectoryLocator _locator;
    private readonly CharacterFolderService _folders;
    private readonly CharacterNameService _names;
    private readonly CharacterRegistry _registry;
    private readonly SyncStateStore _state;
    private readonly SyncLog _log;
    private readonly FileSyncService _sync;
    private readonly SaveWatcher _watcher;
    private readonly CharacterFolderCleanup _cleanup;
    private readonly WindowSystem _windows = new("FF14DataAysnc");
    private readonly ConfigWindow _window;
    private readonly ICommandManager _commands;
    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IPluginLog _pluginLog;

    private string? _activeCharacter;
    private CharacterFolder? _lastFolder;
    private SyncTriggerMode _appliedMode;
    private DateTime _watchHoldUntil = DateTime.MinValue;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IFramework framework,
        IClientState clientState,
        IPlayerState playerState,
        IPluginLog log)
    {
        _pluginInterface = pluginInterface;
        _commands = commands;
        _framework = framework;
        _clientState = clientState;
        _pluginLog = log;

        _config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        _config.Initialize(pluginInterface);

        _locator = new SaveDirectoryLocator(_config, log);
        _folders = new CharacterFolderService(_config, _locator, clientState, playerState, log);
        _folders.Refresh();
        _names = new CharacterNameService(_config, playerState);

        // 日志要落到存档根目录下，而存档根是延迟解析的，所以这里传委托而不是路径。
        _log = new SyncLog(() => _folders.BaseDirectory, log);

        _registry = new CharacterRegistry(_config, _log);
        _registry.RegisterBaseline(_folders.Folders, _folders.BaseDirectory);

        _state = new SyncStateStore(() => _folders.BaseDirectory, log);
        _sync = new FileSyncService(_config, _folders, _registry, _state, _log, log);
        _sync.Start();

        _watcher = new SaveWatcher(_sync, _log);
        _cleanup = new CharacterFolderCleanup(_config, _folders, _state, _log, log);
        _window = new ConfigWindow(_config, _folders, _locator, _registry, _sync, _log, _names, _cleanup);
        _windows.AddWindow(_window);

        _pluginInterface.UiBuilder.Draw += _windows.Draw;
        _pluginInterface.UiBuilder.OpenMainUi += OpenWindow;
        _pluginInterface.UiBuilder.OpenConfigUi += OpenWindow;
        _framework.Update += OnFrameworkUpdate;
        _clientState.Logout += OnLogout;

        _appliedMode = _config.Mode;

        _commands.AddHandler(PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开角色配置同步窗口；/ds sync 立即同步全部",
        });

        if (_folders.BaseDirectory is null)
        {
            _log.Warn("没有找到存档目录，请在窗口里手动指定");
            log.Warning("[FF14DataAysnc] 没有找到存档目录");
        }

        log.Information("[FF14DataAysnc] 已加载");
    }

    public string Name => "角色配置同步";

    public void Dispose()
    {
        _framework.Update -= OnFrameworkUpdate;
        _clientState.Logout -= OnLogout;
        _pluginInterface.UiBuilder.Draw -= _windows.Draw;
        _pluginInterface.UiBuilder.OpenMainUi -= OpenWindow;
        _pluginInterface.UiBuilder.OpenConfigUi -= OpenWindow;
        _commands.RemoveHandler(PrimaryCommand);

        RunShutdownSync();

        _watcher.Dispose();
        _sync.Dispose();
        _state.Flush();
        _config.Save();
        _log.Dispose();
        _windows.RemoveAllWindows();
    }

    /// <summary>
    /// 插件卸载阶段的收尾：这里既是"直接退出游戏"的唯一机会，也会在插件重载时被调用。
    /// 无论是否真的写入，都留一条时间线日志，用来判断我们是否赶在客户端写盘之后。
    /// </summary>
    private void RunShutdownSync()
    {
        // 卸载流程究竟有没有被调用，是"直接退出游戏无效"的第一待判定项，
        // 所以这条记录放在所有条件判断之前，任何分支都会先留痕。
        ShutdownTrace.Write(
            _folders.BaseDirectory,
            $"进入卸载流程：角色={(_lastFolder ?? _folders.Current)?.Name ?? "未知"}，登录中={_clientState.IsLoggedIn}");

        try
        {
            var folder = _lastFolder ?? _folders.Current;
            if (folder is null)
            {
                _pluginLog.Warning("[FF14DataAysnc] 卸载：没有当前角色，无需退出同步");
                return;
            }

            // 卫月默认只显示插件的警告及以上等级，这两条是唯一的退出取证机会，所以用 Warning 输出。
            var context = _sync.DescribeShutdownContext(folder);
            _pluginLog.Warning($"[FF14DataAysnc] 卸载诊断：未登录={!_clientState.IsLoggedIn}；{context}");

            var result = _sync.SyncOnShutdown(folder);
            _pluginLog.Warning($"[FF14DataAysnc] 卸载同步：{result}");
        }
        catch (Exception ex)
        {
            // 卸载阶段绝不能把异常抛给卫月，否则会变成"插件卸载失败"。
            _pluginLog.Warning(ex, "[FF14DataAysnc] 卸载同步异常");
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var current = _folders.Current;

        // 同步方式被改动：立刻把监听状态调整过来。
        if (_appliedMode != _config.Mode)
        {
            _appliedMode = _config.Mode;
            _activeCharacter = null;
            _watchHoldUntil = DateTime.MinValue;
            _log.Info($"同步方式切换为 {DescribeMode(_config.Mode)}");
        }

        if (current is not null)
        {
            _lastFolder = current;
        }

        if (current is null)
        {
            // 登出后会有一小段时间客户端才开始写存档，这段时间保持监听。
            var keepWatching = _config.Mode == SyncTriggerMode.LiveWatch &&
                               DateTime.UtcNow < _watchHoldUntil;

            if (_activeCharacter is not null && !keepWatching)
            {
                _activeCharacter = null;
                _watcher.Retarget(null);
            }

            return;
        }

        if (string.Equals(_activeCharacter, current.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _activeCharacter = current.Name;
        _lastFolder = current;
        _names.UpdateFromCurrent(current.Name, _folders.CurrentCharacterName);
        _watcher.Retarget(_config.Mode == SyncTriggerMode.LiveWatch ? current : null);
        _log.Info($"当前角色切换为 {current.Name}");

        if (_config.CatchUpOnLogin)
        {
            _sync.QueueCatchUp(current);
        }
    }

    /// <summary>
    /// 客户端登出：回登录界面、切角色、乃至直接关客户端都会先走到这里。
    /// 只有正常登出才会执行同步；进程被强杀/崩溃时这段代码根本不会运行，
    /// 所以不会出现"写到一半的存档被复制出去"。
    /// </summary>
    private void OnLogout(int type, int code)
    {
        var folder = _lastFolder ?? _folders.Current;

        // 这条记录是整个时序判定的基准点：它相对客户端写存档的时刻是早还是晚，
        // 决定了登出同步能不能读到客户端这一轮的最终内容。
        ShutdownTrace.Write(
            _folders.BaseDirectory,
            $"登出事件 type={type} code={code}，模式={DescribeMode(_config.Mode)}，" +
            $"角色={folder?.Name ?? "未知"}，登录中={_clientState.IsLoggedIn}");

        if (_config.Mode == SyncTriggerMode.LiveWatch)
        {
            // 让监听器继续盯着，把登出过程中的写入也抓下来。
            _watchHoldUntil = DateTime.UtcNow + LogoutWatchGrace;
        }

        if (folder is null)
        {
            _log.Warn("登出时无法确定当前角色目录，跳过同步");
            return;
        }

        switch (_config.Mode)
        {
            case SyncTriggerMode.OnLogout:
                _log.Info($"角色 {folder.Name} 登出，等待存档写完后同步");
                _sync.QueueLogoutSync(folder);
                break;

            case SyncTriggerMode.LiveWatch:
                // 兜底：即使监听漏了事件，也在登出后整体校一遍。
                _sync.QueueLogoutSync(folder);
                break;
        }
    }

    private void OnCommand(string command, string arguments)
    {
        var argument = arguments.Trim();

        if (argument.Equals("sync", StringComparison.OrdinalIgnoreCase))
        {
            var current = _folders.Current;
            if (current is null)
            {
                _log.Warn("未登录，无法同步");
                return;
            }

            _sync.SyncAll(current);
            _log.Info("已提交手动同步任务");
            return;
        }


        _window.IsOpen = true;
    }

    private static string DescribeMode(SyncTriggerMode mode) => mode switch
    {
        SyncTriggerMode.Manual => "手动",
        SyncTriggerMode.LiveWatch => "实时监听",
        SyncTriggerMode.OnLogout => "登出时",
        _ => mode.ToString(),
    };

    private void OpenWindow() => _window.IsOpen = true;
}
