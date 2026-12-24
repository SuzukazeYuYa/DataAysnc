using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Dalamud.Plugin.Services;

namespace FF14DataAysnc.Services;

internal enum SyncLogLevel
{
    Info,
    Warn,
    Error,
}

internal readonly record struct SyncLogEntry(DateTime Time, SyncLogLevel Level, string Message);

/// <summary>
/// 同步日志。内存里留最近 <see cref="Capacity"/> 条供界面显示，同时全量追加到
/// <c>&lt;存档根&gt;\_FfxivDataSync\sync.log</c>：重启游戏后还能看到上次的记录，
/// 「昨晚退出到底同步没同步」这类问题只能靠这份文件回答。
/// 文件不轮转、不裁剪——一天几十行，一年的量也就几 MB，按保留价值远比按体积划算。
/// </summary>
internal sealed class SyncLog : IDisposable
{
    private const int Capacity = 1000;
    private const string FolderName = "_FfxivDataSync";
    private const string FileName = "sync.log";
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.fff";

    private readonly Func<string?> _baseDirectoryProvider;
    private readonly IPluginLog? _pluginLog;
    private readonly Queue<SyncLogEntry> _entries = new(Capacity);
    private readonly object _gate = new();

    private StreamWriter? _writer;
    private string? _writerPath;
    private bool _loaded;

    public SyncLog(Func<string?> baseDirectoryProvider, IPluginLog? pluginLog = null)
    {
        _baseDirectoryProvider = baseDirectoryProvider;
        _pluginLog = pluginLog;
    }

    public void Info(string message) => Add(SyncLogLevel.Info, message);

    public void Warn(string message) => Add(SyncLogLevel.Warn, message);

    public void Error(string message) => Add(SyncLogLevel.Error, message);

    private void Add(SyncLogLevel level, string message)
    {
        var entry = new SyncLogEntry(DateTime.Now, level, message);

        lock (_gate)
        {
            EnsureLoadedCore();

            if (_entries.Count >= Capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
            AppendCore(entry);
        }
    }

    /// <summary>按时间正序返回（最早在前），界面自己决定怎么排。</summary>
    public IReadOnlyList<SyncLogEntry> Snapshot()
    {
        lock (_gate)
        {
            EnsureLoadedCore();
            return [.. _entries];
        }
    }

    /// <summary>清空内存与磁盘上的日志。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _loaded = true;

            CloseWriterCore();

            var directory = ResolveDirectory();
            if (directory is null)
            {
                return;
            }

            try
            {
                var path = Path.Combine(directory, FileName);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException ex)
            {
                Report($"清空日志文件失败：{ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                Report($"清空日志文件失败：{ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            CloseWriterCore();
        }
    }

    private void AppendCore(SyncLogEntry entry)
    {
        try
        {
            EnsureWriterCore()?.WriteLine(Format(entry));
        }
        catch (IOException ex)
        {
            Report($"日志写入失败：{ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Report($"日志写入失败：{ex.Message}");
        }
    }

    /// <summary>日志文件是追加写的，存档目录换了（或在启动早期还没解析出来）就换一个文件继续写。</summary>
    private StreamWriter? EnsureWriterCore()
    {
        var directory = ResolveDirectory();
        if (directory is null)
        {
            return null;
        }

        var path = Path.Combine(directory, FileName);
        if (_writer is not null && string.Equals(_writerPath, path, StringComparison.OrdinalIgnoreCase))
        {
            return _writer;
        }

        CloseWriterCore();

        Directory.CreateDirectory(directory);

        // 独占写会挡住用户自己在编辑器里看日志，所以共享读写；AutoFlush 保证崩溃时也不丢已产生的记录。
        var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        _writerPath = path;
        return _writer;
    }

    private void CloseWriterCore()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (IOException)
        {
            // 关流失败不影响后续逻辑，下次打开会重新建。
        }

        _writer = null;
        _writerPath = null;
    }

    /// <summary>首次用到时把磁盘上最近的若干条读回内存，避免启动就把几十万行全读进来。</summary>
    private void EnsureLoadedCore()
    {
        if (_loaded)
        {
            return;
        }

        var directory = ResolveDirectory();
        if (directory is null)
        {
            // 存档根还没解析出来（没找到、或用户还没指定），这次不标记已加载，等能定位后再读历史。
            return;
        }

        _loaded = true;

        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            var tail = new Queue<string>(Capacity);
            foreach (var line in File.ReadLines(path))
            {
                if (tail.Count >= Capacity)
                {
                    tail.Dequeue();
                }

                tail.Enqueue(line);
            }

            foreach (var line in tail)
            {
                if (TryParse(line, out var entry))
                {
                    _entries.Enqueue(entry);
                }
            }
        }
        catch (IOException ex)
        {
            Report($"读取日志文件失败：{ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Report($"读取日志文件失败：{ex.Message}");
        }
    }

    private string? ResolveDirectory()
    {
        var baseDirectory = _baseDirectoryProvider();
        return string.IsNullOrEmpty(baseDirectory) ? null : Path.Combine(baseDirectory, FolderName);
    }

    private void Report(string message)
    {
        try
        {
            _pluginLog?.Warning("[FF14DataAysnc] " + message);
        }
        catch (ObjectDisposedException)
        {
            // 插件正在卸载，日志服务可能已经不可用，忽略。
        }
    }

    private static string Format(SyncLogEntry entry) =>
        $"{entry.Time.ToString(TimeFormat, CultureInfo.InvariantCulture)} [{LevelText(entry.Level)}] {entry.Message.ReplaceLineEndings(" ")}";

    private static string LevelText(SyncLogLevel level) => level switch
    {
        SyncLogLevel.Warn => "警告",
        SyncLogLevel.Error => "错误",
        _ => "信息",
    };

    /// <summary>解析一行 <c>时间 [级别] 内容</c>；格式不认识就跳过，不让历史文件里的一行脏数据毁掉整次加载。</summary>
    private static bool TryParse(string line, out SyncLogEntry entry)
    {
        entry = default;

        // "yyyy-MM-dd HH:mm:ss.fff" 正好 23 个字符，后面紧跟空格与 '['。
        const int timeLength = 23;
        if (line.Length < timeLength + 4 || line[timeLength] != ' ' || line[timeLength + 1] != '[')
        {
            return false;
        }

        var closing = line.IndexOf(']', timeLength + 2);
        if (closing < 0)
        {
            return false;
        }

        if (!DateTime.TryParseExact(
                line[..timeLength],
                TimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var time))
        {
            return false;
        }

        var level = line[(timeLength + 2)..closing] switch
        {
            "警告" => SyncLogLevel.Warn,
            "错误" => SyncLogLevel.Error,
            _ => SyncLogLevel.Info,
        };

        var messageStart = closing + 2 <= line.Length ? closing + 2 : line.Length;
        entry = new SyncLogEntry(time, level, line[messageStart..]);
        return true;
    }
}
