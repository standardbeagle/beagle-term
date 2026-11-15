using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Bounded, insertion-ordered window of the <see cref="ObjectData"/> a single pipeline produced,
/// exposed to PowerShell as <c>$__LastObjects</c> and snapshotted into <c>$__History</c>.
///
/// A command like <c>Get-ChildItem -Recurse C:\</c> can emit millions of objects; retaining every
/// converted <see cref="ObjectData"/> for the life of the shared daemon is the leak this bounds.
/// The client already receives every object as it is produced (streaming), so the engine only
/// needs a recent tail for post-command introspection. Eviction is oldest-first, matching
/// <see cref="ScreenObjectStore"/>: the window means "the most recent results", not an archive.
///
/// Two budgets apply at once. Count alone lets one huge object pin megabytes; bytes alone lets a
/// million tiny objects pin a million references. Whichever is hit first evicts.
/// </summary>
public sealed class ResultObjectWindow
{
    /// <summary>
    /// Default retained-object ceiling. Large enough for any result a user reads interactively,
    /// small enough that the per-command copy into the runspace stays cheap.
    /// </summary>
    public const int DefaultMaxCount = 1000;

    /// <summary>Default retained-byte ceiling for one command's result window.</summary>
    public const long DefaultMaxBytes = 4L * 1024 * 1024;

    private readonly int _maxCount;
    private readonly long _maxBytes;
    private readonly object _lock = new();
    private readonly Queue<(ObjectData Item, long Size)> _items = new();
    private long _bytes;

    public ResultObjectWindow(int maxCount = DefaultMaxCount, long maxBytes = DefaultMaxBytes)
    {
        if (maxCount <= 0) throw new ArgumentOutOfRangeException(nameof(maxCount));
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _maxCount = maxCount;
        _maxBytes = maxBytes;
    }

    public int Count
    {
        get { lock (_lock) return _items.Count; }
    }

    public long EstimatedBytes
    {
        get { lock (_lock) return _bytes; }
    }

    /// <summary>
    /// Adds an object, then evicts from the oldest end until both budgets hold. The newest item is
    /// always kept even when it alone exceeds the byte budget, so a single large object is still
    /// visible rather than evicted by itself.
    /// </summary>
    public void Add(ObjectData obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var size = EstimateSize(obj);

        lock (_lock)
        {
            _items.Enqueue((obj, size));
            _bytes += size;

            while (_items.Count > 1 && (_items.Count > _maxCount || _bytes > _maxBytes))
            {
                var (_, removedSize) = _items.Dequeue();
                _bytes -= removedSize;
            }
        }
    }

    public ObjectData[] Snapshot()
    {
        lock (_lock) return _items.Select(e => e.Item).ToArray();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            _bytes = 0;
        }
    }

    /// <summary>
    /// Approximate managed footprint of one object. Exact sizing is not possible without a
    /// serializer, and only needs to be proportionate across objects for the byte budget to work.
    /// </summary>
    public static long EstimateSize(ObjectData obj)
    {
        long size = 160;
        size += StringSize(obj.Id);
        size += StringSize(obj.TypeName);
        size += StringSize(obj.DisplayName);
        size += StringSize(obj.Path);
        size += StringSize(obj.Widget);

        foreach (var property in obj.Properties)
        {
            size += StringSize(property.Key);
            size += ValueSize(property.Value);
        }

        foreach (var column in obj.Columns)
        {
            size += StringSize(column.Name) + StringSize(column.Label) + 24;
        }

        foreach (var value in obj.ColumnValues)
        {
            size += StringSize(value);
        }

        foreach (var action in obj.Actions)
        {
            size += StringSize(action.Icon) + StringSize(action.Label) + StringSize(action.Title)
                  + StringSize(action.ActionType) + StringSize(action.Value) + 32;
        }

        return size;
    }

    public static long EstimateSize(IEnumerable<ObjectData> items)
    {
        long total = 0;
        foreach (var item in items)
        {
            total += EstimateSize(item);
        }
        return total;
    }

    private static long StringSize(string? value) =>
        string.IsNullOrEmpty(value) ? 0 : value.Length * 2L + 24;

    private static long ValueSize(object? value) => value switch
    {
        null => 0,
        string s => StringSize(s),
        System.Collections.IEnumerable e when value is not string => SequenceSize(e),
        _ => 16
    };

    // What `e.Cast<object?>().Sum(ValueSize)` computed, without its iterator and delegate per value.
    private static long SequenceSize(System.Collections.IEnumerable items)
    {
        long total = 0;
        foreach (var item in items) total += ValueSize(item);
        return total;
    }
}
