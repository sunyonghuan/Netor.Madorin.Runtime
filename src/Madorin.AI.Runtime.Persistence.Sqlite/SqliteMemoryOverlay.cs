using System.Collections.Concurrent;

namespace Madorin.AI.Runtime.Persistence.Sqlite;

/// <summary>
/// 同一 SQLite 数据源的进程内写后读覆盖层。写入先更新内存，读取优先读内存，
/// 避免异步批量提交期间同一进程读到旧值。条目带创建时间，与数据库同值的
/// 写操作共用条目；超过缓存时间后自动移除。
/// </summary>
public sealed class SqliteMemoryOverlay
{
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, SqliteMemoryOverlay> Overlays =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Timer PruneTimer = new(
        static _ => PruneAll(),
        state: null,
        PruneInterval,
        PruneInterval);

    private readonly ConcurrentDictionary<string, OverlayEntry> _entries =
        new(StringComparer.Ordinal);

    public static SqliteMemoryOverlay ForDataSource(string dataSource)
    {
        var key = string.IsNullOrWhiteSpace(dataSource)
            ? ":memory:" + Guid.NewGuid().ToString("N")
            : Path.GetFullPath(dataSource);
        return Overlays.GetOrAdd(
            key,
            static _ => new SqliteMemoryOverlay());
    }

    public void Set(string key, object value, TimeSpan? ttl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _entries[key] = new OverlayEntry(
            value,
            Environment.TickCount64 + (long)(ttl ?? TimeSpan.FromMinutes(5)).TotalMilliseconds);
    }

    internal void Set(
        string key,
        object value,
        TimeSpan? ttl,
        int generation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _entries[key] = new OverlayEntry(
            value,
            Environment.TickCount64 + (long)(ttl ?? TimeSpan.FromMinutes(5)).TotalMilliseconds,
            generation);
    }

    internal bool TryGetGeneration(string key, out int generation)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            generation = entry.Generation;
            return true;
        }

        generation = 0;
        return false;
    }

    internal bool TryGetValue(string key, out object? value)
    {
        if (_entries.TryGetValue(key, out var entry)
            && entry.ExpiresAt >= Environment.TickCount64)
        {
            value = entry.Value;
            return true;
        }

        if (_entries.TryGetValue(key, out entry))
        {
            _entries.TryRemove(new KeyValuePair<string, OverlayEntry>(key, entry));
        }

        value = null;
        return false;
    }

    internal bool TryRemoveGeneration(string key, int generation, object? value = null)
    {
        if (_entries.TryGetValue(key, out var entry)
            && entry.Generation == generation
            && (value is null || ReferenceEquals(entry.Value, value)))
        {
            return _entries.TryRemove(new KeyValuePair<string, OverlayEntry>(key, entry));
        }

        return false;
    }

    public bool TryGet<T>(string key, out T value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (_entries.TryGetValue(key, out var entry)
            && entry.Value is T typed
            && entry.ExpiresAt >= Environment.TickCount64)
        {
            value = typed;
            return true;
        }

        if (_entries.TryGetValue(key, out entry)
            && entry.ExpiresAt < Environment.TickCount64)
        {
            _entries.TryRemove(key, out _);
        }

        value = default!;
        return false;
    }

    public void Remove(string key)
    {
        _entries.TryRemove(key, out _);
    }

    public int PruneExpired()
    {
        var now = Environment.TickCount64;
        var removed = 0;
        foreach (var entry in _entries)
        {
            if (entry.Value.ExpiresAt < now
                && _entries.TryRemove(entry.Key, out _))
            {
                removed++;
            }
        }

        return removed;
    }

    public string[] KeysStartingWith(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return _entries.Keys
            .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .ToArray();
    }

    internal T[] SnapshotPrefix<T>(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var now = Environment.TickCount64;
        var values = new List<T>();
        foreach (var entry in _entries)
        {
            if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (entry.Value.ExpiresAt < now)
            {
                _entries.TryRemove(entry);
                continue;
            }

            if (entry.Value is T typed)
            {
                values.Add(typed);
            }
        }

        return values.ToArray();
    }

    private static void PruneAll()
    {
        foreach (var overlay in Overlays.Values)
        {
            overlay.PruneExpired();
        }
    }

    private sealed record OverlayEntry(object Value, long ExpiresAt, int Generation = 0);
}
