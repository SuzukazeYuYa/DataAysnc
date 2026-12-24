using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace FF14DataAysnc.Model;

/// <summary>
/// 文件指纹。长度 + SHA-256，用来判断两个文件内容是否相同。
/// 不能靠文件 ID 判断：客户端的 MFT 记录号会被反复复用。
/// </summary>
internal readonly record struct FileFingerprint(long Length, string Hash)
{
    /// <summary>表示读取失败或文件不存在。</summary>
    public static FileFingerprint None => new(-1, string.Empty);

    public bool IsValid => Length >= 0 && Hash.Length > 0;

    /// <summary>读取文件指纹；读取失败返回 <see cref="None"/>。</summary>
    public static FileFingerprint Create(string path)
    {
        try
        {
            // 共享读：客户端可能正持有句柄，且它落盘时会改名/替换。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var hash = SHA256.HashData(stream);
            return new FileFingerprint(stream.Length, Convert.ToHexString(hash));
        }
        catch (IOException)
        {
            return None;
        }
        catch (UnauthorizedAccessException)
        {
            return None;
        }
    }

    /// <summary>序列化成 "长度:哈希"，便于写入状态文件。</summary>
    public string Serialize() => $"{Length}:{Hash}";

    /// <summary>从 "长度:哈希" 反序列化；格式不合法返回 <see cref="None"/>。</summary>
    public static FileFingerprint Deserialize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return None;
        }

        var separator = text.IndexOf(':');
        if (separator <= 0 || !long.TryParse(text.AsSpan(0, separator), out var length))
        {
            return None;
        }

        return new FileFingerprint(length, text[(separator + 1)..]);
    }
}

/// <summary>存档目录中单个文件在某个角色下的存在情况，供界面统计使用。</summary>
internal sealed record SyncFileInfo(string FileName, int CharacterCount, IReadOnlyList<long> Sizes, bool ExistsInCurrent);
