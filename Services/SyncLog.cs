using System;
using System.Collections.Generic;

namespace FF14DataAysnc.Services;

internal enum SyncLogLevel
{
    Info,
    Warn,
    Error,
}

internal readonly record struct SyncLogEntry(DateTime Time, SyncLogLevel Level, string Message);

/// <summary>固定容量的内存日志，供界面展示与问题排查。</summary>
internal sealed class SyncLog
{
    private const int Capacity = 300;

    private readonly Queue<SyncLogEntry> _entries = new(Capacity);
    private readonly object _gate = new();

    public void Info(string message) => Add(SyncLogLevel.Info, message);

    public void Warn(string message) => Add(SyncLogLevel.Warn, message);

    public void Error(string message) => Add(SyncLogLevel.Error, message);

    private void Add(SyncLogLevel level, string message)
    {
        var entry = new SyncLogEntry(DateTime.Now, level, message);
        lock (_gate)
        {
            if (_entries.Count >= Capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }
    }

    public IReadOnlyList<SyncLogEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}
