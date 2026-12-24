using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Dalamud.Plugin.Services;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>候选存档目录的优先级。数字越小越优先，规则按客户端发行版固定，不靠猜测。</summary>
internal enum SaveDirectoryTier
{
    /// <summary>国服：My Games 跟随游戏安装目录，由运行中游戏进程的位置推出。</summary>
    GameFolder = 0,

    /// <summary>国际服/默认安装：My Games 在「文档」下。</summary>
    Documents = 1,

    /// <summary>上面都没命中时的兜底扫描。</summary>
    Fallback = 2,
}

/// <summary>一个候选存档目录及其活跃度。</summary>
internal sealed record SaveDirectoryCandidate(
    string Path,
    DateTime NewestWriteUtc,
    bool IsValid,
    SaveDirectoryTier Tier)
{
    public string TierText => Tier switch
    {
        SaveDirectoryTier.GameFolder => "国服·游戏目录",
        SaveDirectoryTier.Documents => "国际服·文档",
        _ => "扫描兜底",
    };
}

/// <summary>
/// 定位存档根目录。
///
/// 位置规则是确定的，不靠"哪个目录更新"去猜：
///   · 国服：存档在游戏安装目录下，形如 &lt;安装&gt;\game\My Games\FINAL FANTASY XIV - A Realm Reborn；
///   · 国际服：存档在「文档」下，形如 %USERPROFILE%\Documents\My Games\FINAL FANTASY XIV - A Realm Reborn。
///
/// 卫月是注入进 ffxiv_dx11.exe 的，所以"当前进程的 exe 所在目录"就是玩家此刻真正在跑的那个客户端，
/// 从它往上反推就是国服该用的目录。这样同一台机器上装着国服+国际服、或者留着旧安装的死人目录时，
/// 也不会串到别的存档上去。
///
/// 判定顺序：
///   1. 用户在界面里手动指定的目录（显式意图最高）；
///   2. 国服层：从游戏进程位置推出的目录，存在即用；
///   3. 国际服层：「文档」与 OneDrive 文档；
///   4. 兜底层：各盘常见布局。
/// 同一层里有多个可用目录时，才用"最近写入"挑最新的那个。
/// </summary>
internal sealed class SaveDirectoryLocator
{
    private const string FolderName = "FINAL FANTASY XIV - A Realm Reborn";

    /// <summary>目录最近写入超过这个时间就认为可能不是活目录，界面上标红。</summary>
    public static readonly TimeSpan StaleThreshold = TimeSpan.FromDays(7);

    private readonly Configuration _config;
    private readonly IPluginLog _log;

    private List<SaveDirectoryCandidate> _candidates = [];

    public SaveDirectoryLocator(Configuration config, IPluginLog log)
    {
        _config = config;
        _log = log;
    }

    /// <summary>当前生效的存档根目录；未找到时为 null。</summary>
    public string? BaseDirectory { get; private set; }

    /// <summary>当前目录的最近写入时间，用于界面提示是不是活目录。</summary>
    public DateTime BaseDirectoryNewestWriteUtc { get; private set; }

    /// <summary>上次探测到的全部候选（含无效的），供界面展示与手动切换。</summary>
    public IReadOnlyList<SaveDirectoryCandidate> Candidates => _candidates;

    /// <summary>重新探测。</summary>
    public string? Resolve(bool forceRedetect = false)
    {
        if (!forceRedetect && BaseDirectory is not null && IsValid(BaseDirectory))
        {
            return BaseDirectory;
        }

        _candidates = CollectCandidates();

        if (!string.IsNullOrWhiteSpace(_config.SaveDirectory) && IsValid(_config.SaveDirectory))
        {
            return Select(_config.SaveDirectory.TrimEnd(Path.DirectorySeparatorChar), "手动指定");
        }

        var best = _candidates
            .Where(x => x.IsValid)
            .OrderBy(x => x.Tier)
            .ThenByDescending(x => x.NewestWriteUtc)
            .FirstOrDefault();

        if (best is not null)
        {
            return Select(best.Path, best.TierText);
        }

        BaseDirectory = null;
        BaseDirectoryNewestWriteUtc = DateTime.MinValue;

        if (!string.IsNullOrWhiteSpace(_config.SaveDirectory))
        {
            _log.Warning($"[FF14DataAysnc] 配置的存档目录无效：{_config.SaveDirectory}");
        }

        return null;
    }

    private string Select(string directory, string reason)
    {
        BaseDirectory = directory;
        BaseDirectoryNewestWriteUtc = GetNewestWriteUtc(directory);

        // 这条用 Warning：卫月默认只显示插件的警告及以上等级，而"选错目录"正是最需要被人看见的故障。
        if (BaseDirectoryNewestWriteUtc != DateTime.MinValue &&
            DateTime.UtcNow - BaseDirectoryNewestWriteUtc > StaleThreshold)
        {
            _log.Warning(
                $"[FF14DataAysnc] 存档目录 {directory}（{reason}）最后写入是 " +
                $"{BaseDirectoryNewestWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}，已经很久没动过。" +
                "如果当前正在游戏里，说明这套不是活的存档，请在插件窗口的「候选目录」里切换。");
        }

        foreach (var other in _candidates.Where(x => x.IsValid &&
                                                    !string.Equals(x.Path, directory, StringComparison.OrdinalIgnoreCase)))
        {
            _log.Warning(
                $"[FF14DataAysnc] 同时存在另一个候选目录：{other.Path}，最后写入 " +
                $"{other.NewestWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}（{other.TierText}）");
        }

        return BaseDirectory;
    }

    /// <summary>列出全部候选并逐个测活，按优先级与活跃度排序。</summary>
    public List<SaveDirectoryCandidate> CollectCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SaveDirectoryCandidate>();

        foreach (var (path, tier) in EnumerateCandidates())
        {
            var normalized = path.TrimEnd(Path.DirectorySeparatorChar);
            if (!seen.Add(normalized))
            {
                continue;
            }

            var valid = IsValid(normalized);
            result.Add(new SaveDirectoryCandidate(
                normalized,
                valid ? GetNewestWriteUtc(normalized) : DateTime.MinValue,
                valid,
                tier));
        }

        return result
            .OrderBy(x => x.Tier)
            .ThenByDescending(x => x.IsValid)
            .ThenByDescending(x => x.NewestWriteUtc)
            .ToList();
    }

    /// <summary>目录里最新的写入时间：根目录本身 + 各角色目录（客户端每次保存都会改名，会刷新目录时间）。</summary>
    public static DateTime GetNewestWriteUtc(string directory)
    {
        var newest = DateTime.MinValue;

        try
        {
            newest = System.IO.Directory.GetLastWriteTimeUtc(directory);

            foreach (var child in System.IO.Directory.EnumerateDirectories(directory))
            {
                if (!CharacterFolder.IsCharacterFolderName(Path.GetFileName(child)))
                {
                    continue;
                }

                var time = System.IO.Directory.GetLastWriteTimeUtc(child);
                if (time > newest)
                {
                    newest = time;
                }
            }
        }
        catch (IOException)
        {
            return newest;
        }
        catch (UnauthorizedAccessException)
        {
            return newest;
        }

        return newest;
    }

    /// <summary>校验目录存在且至少包含一个角色目录。</summary>
    public static bool IsValid(string directory)
    {
        try
        {
            if (!System.IO.Directory.Exists(directory))
            {
                return false;
            }

            foreach (var child in System.IO.Directory.EnumerateDirectories(directory))
            {
                if (CharacterFolder.IsCharacterFolderName(Path.GetFileName(child)))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private static IEnumerable<(string Path, SaveDirectoryTier Tier)> EnumerateCandidates()
    {
        // 国服层：从当前进程（就是游戏本体）的位置反推。
        foreach (var derived in EnumerateGameRelativeCandidates())
        {
            yield return (derived, SaveDirectoryTier.GameFolder);
        }

        // 国际服层：「文档」以及被 OneDrive 接管的文档。
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(documents))
        {
            yield return (Path.Combine(documents, "My Games", FolderName), SaveDirectoryTier.Documents);
        }

        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrEmpty(oneDrive))
        {
            yield return (Path.Combine(oneDrive, "Documents", "My Games", FolderName), SaveDirectoryTier.Documents);
        }

        // 兜底层：各固定盘上的常见布局，用于 exe 位置判断不到的情况。
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady)
            {
                continue;
            }

            var root = drive.RootDirectory.FullName;
            yield return (Path.Combine(root, "FinalFantasyXIV", "game", "My Games", FolderName), SaveDirectoryTier.Fallback);
            yield return (Path.Combine(root, "最终幻想XIV", "game", "My Games", FolderName), SaveDirectoryTier.Fallback);
            yield return (Path.Combine(root, "My Games", FolderName), SaveDirectoryTier.Fallback);
        }
    }

    private static IEnumerable<string> EnumerateGameRelativeCandidates()
    {
        string? exePath = null;

        try
        {
            exePath = Environment.ProcessPath;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            exePath = null;
        }

        if (string.IsNullOrEmpty(exePath))
        {
            try
            {
                exePath = Process.GetCurrentProcess().MainModule?.FileName;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                           or NotSupportedException)
            {
                yield break;
            }
        }

        if (string.IsNullOrEmpty(exePath))
        {
            yield break;
        }

        var directory = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(directory))
        {
            yield break;
        }

        // 常见国服布局：
        //   <安装>\game\ffxiv_dx11.exe    → <安装>\game\My Games
        //   <安装>\game\game\ffxiv_dx11.exe → <安装>\game\My Games
        // 所以当前目录、父目录、祖父目录都试一遍。
        var current = new DirectoryInfo(directory);
        for (var i = 0; i < 3 && current is not null; i++)
        {
            yield return Path.Combine(current.FullName, "My Games", FolderName);
            current = current.Parent;
        }
    }
}
