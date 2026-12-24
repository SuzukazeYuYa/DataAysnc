using System;
using System.IO;
using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>
/// 删除角色存档文件夹。这是全插件唯一会删掉用户数据的地方，所以约束写得比功能多：
///   · 只允许删存档根目录的直接子目录，且目录名必须是 FFXIV_CHR 开头；
///   · 当前登录中的角色目录不允许删，客户端还占着里面的文件；
///   · 走回收站而不是直接删，误操作还能从回收站捞回来。
/// 没有角色名的目录也允许删——那正是最该被清理的残留目录，但界面的确认弹窗必须
/// 把"不知道这是谁"写明，不能靠按钮默默放行。
/// 删完顺手把插件配置里关于这个角色的痕迹（角色名、来源资格、排除标记）一并清掉，
/// 否则下次扫描会留下一堆指向不存在目录的孤儿键。
/// </summary>
internal sealed class CharacterFolderCleanup
{
    private const uint FileOpDelete = 0x0003;
    private const ushort FlagSilent = 0x0004;
    private const ushort FlagNoConfirmation = 0x0010;
    private const ushort FlagAllowUndo = 0x0040;
    private const ushort FlagNoErrorUi = 0x0400;

    private readonly Configuration _config;
    private readonly CharacterFolderService _folders;
    private readonly SyncStateStore _state;
    private readonly SyncLog _log;
    private readonly IPluginLog _pluginLog;

    public CharacterFolderCleanup(
        Configuration config,
        CharacterFolderService folders,
        SyncStateStore state,
        SyncLog log,
        IPluginLog pluginLog)
    {
        _config = config;
        _folders = folders;
        _state = state;
        _log = log;
        _pluginLog = pluginLog;
    }

    /// <summary>
    /// 删除一个角色存档文件夹。返回是否真的删掉了，<paramref name="message"/> 是给界面看的回执。
    /// </summary>
    /// <param name="folder">要删的目录。</param>
    /// <param name="characterName">插件记录到的角色名；为空表示这套存档没被识别过，只影响回执文案，不阻止删除。</param>
    public bool TryDelete(CharacterFolder folder, string? characterName, out string message)
    {
        var identified = !string.IsNullOrWhiteSpace(characterName);
        var display = identified ? $"「{characterName}」" : "（未记录角色名）";

        var baseDirectory = _folders.BaseDirectory;
        if (string.IsNullOrEmpty(baseDirectory))
        {
            message = "存档根目录未知，已拒绝删除";
            return false;
        }

        string fullPath;
        string basePath;
        try
        {
            fullPath = Path.GetFullPath(folder.Directory).TrimEnd(Path.DirectorySeparatorChar);
            basePath = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (ArgumentException)
        {
            message = "路径不合法，已拒绝删除";
            return false;
        }
        catch (NotSupportedException)
        {
            message = "路径不合法，已拒绝删除";
            return false;
        }
        catch (PathTooLongException)
        {
            message = "路径过长，已拒绝删除";
            return false;
        }

        // 必须是根目录的直接子目录：既挡住误把根目录本身传进来，也挡住任何形式的路径穿越。
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !string.Equals(parent, basePath, StringComparison.OrdinalIgnoreCase))
        {
            message = "只允许删除存档根目录下的一级角色文件夹";
            return false;
        }

        if (!CharacterFolder.IsCharacterFolderName(folder.Name))
        {
            message = "目录名不是 FFXIV_CHR 开头，已拒绝删除";
            return false;
        }

        var current = _folders.Current;
        if (current is not null && string.Equals(current.Name, folder.Name, StringComparison.OrdinalIgnoreCase))
        {
            message = "这个角色正在登录中，请先退出到登录界面再删";
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            message = "目录已经不存在";
            _folders.Refresh();
            return false;
        }

        if (!MoveToRecycleBin(fullPath, out var error))
        {
            message = $"删除失败：{error}";
            _log.Error($"{message}（{folder.Name}）");
            return false;
        }

        ForgetCharacter(folder.Name);

        message = $"已删除 {display} 的存档文件夹 {folder.Name}（可在回收站还原）";
        _log.Info(message);
        _pluginLog.Information($"[FF14DataAysnc] {message}");

        _folders.Refresh();
        return true;
    }

    /// <summary>清掉插件配置与状态文件里指向这个目录的所有记录。</summary>
    private void ForgetCharacter(string folderName)
    {
        _config.CharacterNames.Remove(folderName);
        _config.SourceEligibleCharacters.Remove(folderName);
        _config.ExcludedCharacters.RemoveAll(x => string.Equals(x, folderName, StringComparison.OrdinalIgnoreCase));
        _config.Save();

        _state.Forget(folderName);
        _state.Flush();
    }

    /// <summary>通过 Shell 把整个目录丢进回收站。失败时返回 false 与原因，绝不退回直接删除。</summary>
    private static bool MoveToRecycleBin(string path, out string error)
    {
        // SHFileOperation 要求路径以双 null 结尾，否则会把相邻内存当成第二个路径。
        var operation = new ShFileOperation
        {
            wFunc = FileOpDelete,
            pFrom = path + '\0' + '\0',
            fFlags = FlagAllowUndo | FlagNoConfirmation | FlagSilent | FlagNoErrorUi,
        };

        try
        {
            var result = SHFileOperation(ref operation);
            if (result == 0 && !operation.fAnyOperationsAborted)
            {
                error = string.Empty;
                return true;
            }

            error = result == 0
                ? "操作被中止"
                : Marshal.GetExceptionForHR(result)?.Message ?? $"Shell 返回错误码 0x{result:X}";
            return false;
        }
        catch (DllNotFoundException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOperation
    {
        public IntPtr hwnd;
        public uint wFunc;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;

        public ushort fFlags;

        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;

        public IntPtr hNameMappings;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShFileOperation operation);
}
