using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// One change to the snapshot: the value at <see cref="P"/> is now <see cref="V"/>, is gone (<see cref="Drop"/>), or is a keyed
/// list whose entries now stand in <see cref="Order"/>. A path names an entry of a keyed list by its key (<see cref="FleetSnapshotLog.KeyOf"/>).
/// </summary>
internal sealed record FleetStepOp(List<string> P, JsonElement? V = null, bool? Drop = null, List<string>? Order = null);

/// <summary>What changed from revision <c>Rev - 1</c> to <c>Rev</c>.</summary>
internal sealed record FleetStepWire(long Rev, List<FleetStepOp> Ops);

/// <summary>The times a revision leaves out: the snapshot's own, each machine's last poll, each usage reading's.</summary>
internal sealed record FleetClockWire(long At, Dictionary<string, long> Polled, Dictionary<string, long>? UsageHosts = null, Dictionary<string, long>? UsageMachines = null)
{
    public static FleetClockWire Of(FleetSnapshotWire s) => new(s.At,
        Times(s.Machines.Select(m => (m.Name, m.PolledAt))),
        s.Usage is { } u ? Times(u.Hosts.Select(h => (h.Name, h.NowAt))) : null,
        s.Usage is { } v ? Times(v.Machines.Select(m => (m.Name, m.NowAt))) : null);

    private static Dictionary<string, long> Times(IEnumerable<(string Name, long? At)> times)
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (name, at) in times) if (at is { } t) d[name] = t;
        return d;
    }
}

/// <summary>The steps that take a reader from <c>Base</c> (or any revision between) to <c>Rev</c>, in place of the snapshot.</summary>
internal sealed record FleetStepsWire(string InstanceId, long Base, long Rev, List<FleetStepWire> Steps, FleetClockWire Clock);

/// <summary>
/// The snapshot's revisions: each is one step from the one before, and the last few steps are kept, so a reader is sent what changed
/// and not the whole snapshot (about 57 KB on a fleet of twelve machines, 28 times a minute, for one value in a hundred). A step holds only onto
/// the revision it was made from; a reader whose revision the log no longer reaches is sent the whole. The steps kept never weigh
/// more than the snapshot: past that the whole is the shorter answer. Model: tests/Statewalk/models/checked/fleet-snapshot-steps.kdl.
/// Not thread-safe; its owner's lock is its lock.
/// </summary>
internal sealed class FleetSnapshotLog
{
    private readonly Queue<(FleetStepWire Step, int Bytes)> _steps = new();
    private byte[]? _content;
    private long _bytes;

    /// <summary>The revision of the content taken last; 0 before the first.</summary>
    public long Rev { get; private set; }

    /// <summary>Takes the snapshot's content (its JSON without the clock). True when it differs from the last, and so is a new revision.</summary>
    public bool Take(byte[] content)
    {
        if (_content is not null && content.AsSpan().SequenceEqual(_content)) return false;
        Rev++;
        if (_content is not null)
        {
            var step = new FleetStepWire(Rev, Diff(_content, content));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(step, BeagleTerm.Terminal.JsonRpcProtocol.SerializerOptions).Length;
            _steps.Enqueue((step, bytes));
            _bytes += bytes;
            while (_bytes > content.Length) _bytes -= _steps.Dequeue().Bytes;
        }
        _content = content;
        return true;
    }

    /// <summary>The steps after <paramref name="rev"/>, none when it is the current one; null when the log does not reach back to it.</summary>
    public List<FleetStepWire>? Since(long rev)
    {
        if (rev < 1 || rev > Rev || Rev - rev > _steps.Count) return null;
        return _steps.Where(s => s.Step.Rev > rev).Select(s => s.Step).ToList();
    }

    /// <summary>The lists whose entries have a key of their own, by path, and that key. Every other list is one value.</summary>
    internal static string? KeyOf(string list, JsonElement entry) => list switch
    {
        "hosts" or "machines" or "usage.hosts" or "usage.machines" => Text(entry, "name"),
        "agents" => Text(entry, "id"),
        "allocations" => Text(entry, "machine") is { } m && Text(entry, "id") is { } id ? $"{m}/{id}" : null,
        _ => null,
    };

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    internal static List<FleetStepOp> Diff(byte[] from, byte[] to)
    {
        using var a = JsonDocument.Parse(from);
        using var b = JsonDocument.Parse(to);
        var ops = new List<FleetStepOp>();
        Diff(a.RootElement, b.RootElement, [], ops);
        return ops;
    }

    private static void Diff(JsonElement a, JsonElement b, List<string> path, List<FleetStepOp> ops)
    {
        if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in a.EnumerateObject()) if (!b.TryGetProperty(p.Name, out _)) ops.Add(new([.. path, p.Name], Drop: true));
            foreach (var p in b.EnumerateObject())
            {
                if (a.TryGetProperty(p.Name, out var was)) Diff(was, p.Value, [.. path, p.Name], ops);
                else ops.Add(new([.. path, p.Name], p.Value.Clone()));
            }
            return;
        }
        if (a.ValueKind == JsonValueKind.Array && b.ValueKind == JsonValueKind.Array
            && Keyed(a, path) is { } before && Keyed(b, path) is { } after)
        {
            var old = before.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
            var kept = after.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var (key, _) in before) if (!kept.Contains(key)) ops.Add(new([.. path, key], Drop: true));
            foreach (var (key, value) in after)
            {
                if (old.TryGetValue(key, out var was)) Diff(was, value, [.. path, key], ops);
                else ops.Add(new([.. path, key], value.Clone()));
            }
            // A reader drops what went and adds what is new at the end. Where that is not the order, it is told the order.
            var reached = before.Select(e => e.Key).Where(kept.Contains).Concat(after.Select(e => e.Key).Where(k => !old.ContainsKey(k)));
            if (!reached.SequenceEqual(after.Select(e => e.Key))) ops.Add(new([.. path], Order: after.Select(e => e.Key).ToList()));
            return;
        }
        if (!JsonElement.DeepEquals(a, b)) ops.Add(new([.. path], b.Clone()));
    }

    /// <summary>The list's entries with their keys; null when one has none or two share one, and the list is then one value.</summary>
    private static List<(string Key, JsonElement Value)>? Keyed(JsonElement list, List<string> path)
    {
        var name = string.Join('.', path);
        var entries = new List<(string, JsonElement)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in list.EnumerateArray())
        {
            if (KeyOf(name, e) is not { } key || !seen.Add(key)) return null;
            entries.Add((key, e));
        }
        return entries;
    }
}
