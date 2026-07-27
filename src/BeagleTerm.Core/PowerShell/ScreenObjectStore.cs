using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Bounded, insertion-ordered store of the widget-bearing objects exposed to PowerShell as
/// <c>$__Screen</c>.
///
/// Previously a plain dictionary cleared only by the <c>clear</c> command, so a session that never
/// cleared retained every widget object it had ever rendered. That was two problems, not one: the
/// obvious retention leak, and a throughput one — the whole map is copied into the runspace
/// variable after EVERY command, so per-command cost grew linearly with everything the session had
/// produced. Capping the store bounds both.
///
/// Eviction is oldest-first, which matches what <c>$__Screen</c> means: the objects currently on
/// screen, not a permanent archive.
/// </summary>
public sealed class ScreenObjectStore
{
    /// <summary>
    /// Default retained-object ceiling. Comfortably above any plausible on-screen working set
    /// while keeping the per-command snapshot copy cheap and bounded.
    /// </summary>
    public const int DefaultCapacity = 500;

    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly Dictionary<string, ObjectData> _objects;
    // Insertion order for eviction. A dictionary alone has no defined order to evict by.
    private readonly Queue<string> _order = new();

    public ScreenObjectStore(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _objects = new Dictionary<string, ObjectData>(capacity);
    }

    public int Count
    {
        get { lock (_lock) return _objects.Count; }
    }

    /// <summary>
    /// Adds or refreshes an object. Re-adding a known id updates it in place and keeps its
    /// original position, so a repeatedly-updated object can't consume more than one slot or
    /// starve the eviction queue with stale duplicate entries.
    /// </summary>
    public void Add(ObjectData obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        lock (_lock)
        {
            if (!_objects.ContainsKey(obj.Id))
                _order.Enqueue(obj.Id);

            _objects[obj.Id] = obj;

            while (_objects.Count > _capacity && _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                _objects.Remove(oldest);
            }
        }
    }

    /// <summary>An independent copy, safe to hand to the runspace as <c>$__Screen</c>.</summary>
    public Dictionary<string, ObjectData> Snapshot()
    {
        lock (_lock) return new Dictionary<string, ObjectData>(_objects);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _objects.Clear();
            _order.Clear();
        }
    }
}
