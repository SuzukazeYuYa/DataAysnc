using System;
using System.IO;
using FF14DataAysnc.Model;

namespace FF14DataAysnc.Services;

/// <summary>
/// 监听当前角色存档目录的变化。
///
/// 客户端的保存流程固定为三步：新建 X.DAT.new.xxx → 旧文件改名 X.DAT.old → .new 改名成 X.DAT。
/// 因此最可靠的"写完"信号是那次改名（.new.* → 正式名）；
/// 同时挂上 Created/Changed 兜底，最终的重复写入由 FileSyncService 的合并窗口与指纹比对吸收。
/// </summary>
internal sealed class SaveWatcher : IDisposable
{
    private const int BufferSize = 64 * 1024;

    private readonly FileSyncService _sync;
    private readonly SyncLog _log;

    private FileSystemWatcher? _watcher;
    private CharacterFolder? _folder;

    public SaveWatcher(FileSyncService sync, SyncLog log)
    {
        _sync = sync;
        _log = log;
    }

    /// <summary>切换到另一个角色目录；传 null 表示停止监听。</summary>
    public void Retarget(CharacterFolder? folder)
    {
        if (string.Equals(_folder?.Name, folder?.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        StopWatching();
        _folder = folder;

        if (folder is null)
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(folder.Directory)
            {
                IncludeSubdirectories = false,
                Filter = "*",
                NotifyFilter = NotifyFilters.FileName
                               | NotifyFilters.LastWrite
                               | NotifyFilters.Size
                               | NotifyFilters.CreationTime,
                InternalBufferSize = BufferSize,
            };

            watcher.Created += OnCreated;
            watcher.Changed += OnChanged;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnError;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
            _log.Info($"开始监听 {folder.Name}");
        }
        catch (IOException ex)
        {
            _log.Error($"监听 {folder.Name} 失败：{ex.Message}");
        }
        catch (ArgumentException ex)
        {
            _log.Error($"监听 {folder.Name} 失败：{ex.Message}");
        }
    }

    private void OnCreated(object sender, FileSystemEventArgs e) => Notify(e.Name);

    private void OnChanged(object sender, FileSystemEventArgs e) => Notify(e.Name);

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        // 旧文件退位（X.DAT → X.DAT.old）不算写完，只有新名字是正式名才处理。
        Notify(e.Name);
    }

    private void Notify(string? fileName)
    {
        try
        {
            if (string.IsNullOrEmpty(fileName) || !CharacterFolderService.IsSyncableFileName(fileName))
            {
                return;
            }

            _sync.NotifyChanged(fileName);
        }
        catch (Exception ex)
        {
            _log.Error($"处理文件事件失败：{ex.Message}");
        }
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        // 事件缓冲区溢出：这一批事件已经丢了，只能提示用户手动同步一次。
        _log.Error($"文件监听缓冲区溢出，可能漏掉改动：{e.GetException().Message}");
    }

    private void StopWatching()
    {
        if (_watcher is null)
        {
            return;
        }

        _watcher.EnableRaisingEvents = false;
        _watcher.Created -= OnCreated;
        _watcher.Changed -= OnChanged;
        _watcher.Renamed -= OnRenamed;
        _watcher.Error -= OnError;
        _watcher.Dispose();
        _watcher = null;
    }

    public void Dispose()
    {
        StopWatching();
        _folder = null;
    }
}
