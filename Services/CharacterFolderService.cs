using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Plugin.Services;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>角色存档目录的枚举与当前角色判定。</summary>
internal sealed class CharacterFolderService
{
    private readonly Configuration _config;
    private readonly SaveDirectoryLocator _locator;
    private readonly IClientState _clientState;
    private readonly IPlayerState _playerState;
    private readonly IPluginLog _log;

    private List<CharacterFolder> _folders = [];
    private ulong _cachedContentId;
    private CharacterFolder? _cachedCurrent;
    private DateTime _nextResolveAttemptUtc = DateTime.MinValue;
    private ulong _warnedContentId;

    public CharacterFolderService(
        Configuration config,
        SaveDirectoryLocator locator,
        IClientState clientState,
        IPlayerState playerState,
        IPluginLog log)
    {
        _config = config;
        _locator = locator;
        _clientState = clientState;
        _playerState = playerState;
        _log = log;
    }

    /// <summary>全部角色目录（不含排除项，排除只在选择目标时生效）。</summary>
    public IReadOnlyList<CharacterFolder> Folders => _folders;

    /// <summary>存档根目录。</summary>
    public string? BaseDirectory => _locator.BaseDirectory;

    /// <summary>重新扫描角色目录。</summary>
    public void Refresh()
    {
        var baseDirectory = _locator.Resolve();
        if (baseDirectory is null)
        {
            _folders = [];
            _cachedCurrent = null;
            return;
        }

        try
        {
            _folders = System.IO.Directory
                .EnumerateDirectories(baseDirectory)
                .Select(Path.GetFileName)
                .Where(name => name is not null && CharacterFolder.IsCharacterFolderName(name))
                .Select(name => new CharacterFolder(Path.Combine(baseDirectory, name!)))
                .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException ex)
        {
            _log.Error(ex, "[FF14DataAysnc] 扫描角色目录失败");
            _folders = [];
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.Error(ex, "[FF14DataAysnc] 扫描角色目录失败");
            _folders = [];
        }

        _cachedCurrent = null;
        _cachedContentId = 0;
    }

    /// <summary>当前登录角色对应的目录；未登录或找不到返回 null。</summary>
    public CharacterFolder? Current
    {
        get
        {
            if (!_clientState.IsLoggedIn)
            {
                _cachedCurrent = null;
                _cachedContentId = 0;
                return null;
            }

            var contentId = _playerState.ContentId;
            if (contentId == 0)
            {
                return null;
            }

            if (_cachedCurrent is not null && _cachedContentId == contentId)
            {
                return _cachedCurrent;
            }

            var expected = CharacterFolder.MakeName(contentId);
            var found = Find(expected);

            if (found is null && DateTime.UtcNow >= _nextResolveAttemptUtc)
            {
                // 新角色第一次登录时目录可能刚被创建，允许重扫一次——但必须限流，
                // 否则存档目录配错时会变成每帧扫盘加每帧报错。
                _nextResolveAttemptUtc = DateTime.UtcNow.AddSeconds(5);
                Refresh();
                found = Find(expected);

                if (found is null && _warnedContentId != contentId)
                {
                    _warnedContentId = contentId;
                    _log.Warning(
                        $"[FF14DataAysnc] 当前角色目录不存在：{expected}；当前存档目录 " +
                        $"{BaseDirectory ?? "(未找到)"}，请在插件窗口里确认目录是否正确");
                }
            }

            if (found is null)
            {
                return null;
            }

            _cachedCurrent = found;
            _cachedContentId = contentId;
            return found;
        }
    }

    private CharacterFolder? Find(string folderName) =>
        _folders.FirstOrDefault(folder => string.Equals(folder.Name, folderName, StringComparison.OrdinalIgnoreCase));

    /// <summary>当前角色名；未登录返回 null。</summary>
    public string? CurrentCharacterName =>
        _clientState.IsLoggedIn ? _playerState.CharacterName : null;

    /// <summary>
    /// 该角色目录下允许参与同步的文件名。
    /// 采用白名单：客户端存档本体一律是 <c>*.DAT</c>，其余扩展名（.rar、.zip、.bak、截图等）一律不参与。
    /// 白名单同时天然排除了以下几种中间态：
    /// <c>X.DAT.old</c>（客户端改名备份）、<c>X.DAT.new.xxxx.xxxx</c>（客户端未落盘的半成品）、
    /// <c>X.DAT.__datasync</c>（本插件写目标的临时文件）。
    /// </summary>
    public static bool IsSyncableFileName(string name) =>
        name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase);

    /// <summary>汇总所有角色目录里出现过的可同步文件，供界面列表使用。</summary>
    public IReadOnlyList<SyncFileInfo> CollectSyncableFiles()
    {
        var current = Current;
        var result = new List<SyncFileInfo>();

        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in _folders)
        {
            foreach (var path in EnumerateFiles(folder))
            {
                names.Add(Path.GetFileName(path));
            }
        }

        foreach (var name in names)
        {
            var sizes = new List<long>();
            var count = 0;
            var inCurrent = false;

            foreach (var folder in _folders)
            {
                var path = Path.Combine(folder.Directory, name);
                if (!File.Exists(path))
                {
                    continue;
                }

                count++;

                try
                {
                    sizes.Add(new FileInfo(path).Length);
                }
                catch (IOException)
                {
                    // 读不到大小忽略即可，界面只用来提示差异。
                }

                if (current is not null && ReferenceEquals(folder, current))
                {
                    inCurrent = true;
                }
            }

            result.Add(new SyncFileInfo(name, count, sizes.Distinct().OrderBy(x => x).ToList(), inCurrent));
        }

        return result;
    }

    /// <summary>该角色目录下的可同步文件名。</summary>
    public IEnumerable<string> GetSyncableFileNames(CharacterFolder folder) =>
        EnumerateFiles(folder).Select(Path.GetFileName).Where(name => name is not null).Select(name => name!);

    /// <summary>同步目标：所有角色目录，排除源目录、配置排除项和当前正在运行的角色。</summary>
    public IReadOnlyList<CharacterFolder> ResolveTargets(CharacterFolder source)
    {
        var running = Current;
        return _folders
            .Where(folder => !string.Equals(folder.Name, source.Name, StringComparison.OrdinalIgnoreCase))
            .Where(folder => !_config.IsCharacterExcluded(folder.Name))
            .Where(folder => running is null ||
                             !string.Equals(folder.Name, running.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static IEnumerable<string> EnumerateFiles(CharacterFolder folder)
    {
        try
        {
            return System.IO.Directory
                .EnumerateFiles(folder.Directory)
                .Where(path => IsSyncableFileName(Path.GetFileName(path)))
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }
}
