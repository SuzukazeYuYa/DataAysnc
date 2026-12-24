using System;
using System.IO;

namespace FF14DataAysnc.Model;

/// <summary>一个角色存档目录，例如 FFXIV_CHR00438D8134CE2627。</summary>
internal sealed class CharacterFolder
{
    public CharacterFolder(string directory)
    {
        Directory = directory;
        Name = Path.GetFileName(directory);
    }

    /// <summary>目录的完整路径。</summary>
    public string Directory { get; }

    /// <summary>目录名，同时作为状态文件的键。</summary>
    public string Name { get; }

    /// <summary>目录名去掉前缀后的 16 位内容 ID（十六进制大写）。</summary>
    public string ContentId => Name.Length > PrefixLength ? Name[PrefixLength..] : string.Empty;

    /// <summary>
    /// 目录的创建时间（UTC）。角色被删除后重新登录会重建目录，创建时间随之刷新，
    /// 这是识别"这套存档是新建/重造的"最硬的一个标记。
    /// </summary>
    public DateTime CreationUtc
    {
        get
        {
            try
            {
                return new DirectoryInfo(Directory).CreationTimeUtc;
            }
            catch (IOException)
            {
                return DateTime.MinValue;
            }
            catch (UnauthorizedAccessException)
            {
                return DateTime.MinValue;
            }
        }
    }

    /// <summary>目录最后写入时间（UTC）。目录内有文件新建/改名/删除都会刷新它。</summary>
    public DateTime LastWriteUtc
    {
        get
        {
            try
            {
                return new DirectoryInfo(Directory).LastWriteTimeUtc;
            }
            catch (IOException)
            {
                return DateTime.MinValue;
            }
            catch (UnauthorizedAccessException)
            {
                return DateTime.MinValue;
            }
        }
    }

    /// <summary>FFXIV_CHR 前缀长度。</summary>
    public const int PrefixLength = 9;

    /// <summary>拼出某个角色内容 ID 对应的目录名。</summary>
    public static string MakeName(ulong contentId) => "FFXIV_CHR" + contentId.ToString("X16");

    /// <summary>判断目录名是否是本插件关心的角色目录。</summary>
    public static bool IsCharacterFolderName(string name) =>
        name.StartsWith("FFXIV_CHR", StringComparison.OrdinalIgnoreCase) && name.Length >= PrefixLength;

    public override string ToString() => Name;
}
