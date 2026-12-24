using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Dalamud.Plugin.Services;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>
/// 记录每个角色各文件最后一次已知的指纹，存放于 _FfxivDataSync\state.json。
/// 用途是"登录补同步"：客户端退出时的写入发生在插件卸载之后，插件抓不到事件，
/// 只能靠登录时比对指纹发现这段时间里变过的文件。
/// 存档目录是延迟解析的，所以这里通过委托每次取当前值。
/// </summary>
internal sealed class SyncStateStore
{
    private const string FileName = "state.json";
    private const string FolderName = "_FfxivDataSync";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Func<string?> _baseDirectoryProvider;
    private readonly IPluginLog _log;
    private readonly object _gate = new();

    private Dictionary<string, Dictionary<string, string>> _data = new(StringComparer.OrdinalIgnoreCase);
    private string? _loadedFrom;
    private bool _dirty;

    public SyncStateStore(Func<string?> baseDirectoryProvider, IPluginLog log)
    {
        _baseDirectoryProvider = baseDirectoryProvider;
        _log = log;
    }

    /// <summary>取某角色某文件的已记录指纹；没有记录返回 null。</summary>
    public FileFingerprint? Get(string characterName, string fileName)
    {
        lock (_gate)
        {
            EnsureLoadedCore();

            if (!_data.TryGetValue(characterName, out var files))
            {
                return null;
            }

            return files.TryGetValue(fileName, out var text) ? FileFingerprint.Deserialize(text) : null;
        }
    }

    /// <summary>记录某角色某文件的指纹。不会立即落盘。</summary>
    public void Set(string characterName, string fileName, FileFingerprint fingerprint)
    {
        if (!fingerprint.IsValid)
        {
            return;
        }

        lock (_gate)
        {
            EnsureLoadedCore();

            if (!_data.TryGetValue(characterName, out var files))
            {
                files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _data[characterName] = files;
            }

            files[fileName] = fingerprint.Serialize();
            _dirty = true;
        }
    }

    /// <summary>
    /// 忘掉某个角色的全部指纹（角色文件夹被删除时调用），免得 state.json 里留下指向
    /// 不存在目录的孤儿键。不会立即落盘，和 Set 一样由 Flush 统一处理。
    /// </summary>
    public void Forget(string characterName)
    {
        lock (_gate)
        {
            EnsureLoadedCore();

            if (_data.Remove(characterName))
            {
                _dirty = true;
            }
        }
    }

    /// <summary>把有改动的状态写回磁盘。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            var directory = ResolveDirectory();
            if (directory is null)
            {
                return;
            }

            try
            {
                System.IO.Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, FileName);
                var temp = path + ".tmp";

                using (var stream = File.Create(temp))
                {
                    JsonSerializer.Serialize(stream, _data, JsonOptions);
                }

                File.Move(temp, path, overwrite: true);
                _dirty = false;
            }
            catch (IOException ex)
            {
                _log.Warning(ex, "[FF14DataAysnc] 状态文件写入失败");
            }
            catch (UnauthorizedAccessException ex)
            {
                _log.Warning(ex, "[FF14DataAysnc] 状态文件写入失败");
            }
        }
    }

    private string? ResolveDirectory()
    {
        var baseDirectory = _baseDirectoryProvider();
        return string.IsNullOrEmpty(baseDirectory) ? null : Path.Combine(baseDirectory, FolderName);
    }

    private void EnsureLoadedCore()
    {
        var directory = ResolveDirectory();
        if (directory is null || string.Equals(directory, _loadedFrom, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _loadedFrom = directory;
        _data = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream);
            if (loaded is not null)
            {
                _data = new Dictionary<string, Dictionary<string, string>>(loaded, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (JsonException ex)
        {
            _log.Warning(ex, "[FF14DataAysnc] 状态文件解析失败，按空状态处理");
        }
        catch (IOException ex)
        {
            _log.Warning(ex, "[FF14DataAysnc] 状态文件读取失败，按空状态处理");
        }
    }
}
