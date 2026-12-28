using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>What a layout id names, for <see cref="IDesktopBackend.OwnerOf"/>.</summary>
internal enum LayoutIdKind { Desktop, Process, Attachment }

/// <summary>
/// Runs layout work one item at a time, in arrival order, FOR EACH HOST that owns what it changes. A write to a host that is
/// asleep waits for the next try to reach it, and with one queue for all hosts everything after it waited too: a split, a
/// reattach or a reload here, for as long as the other host stayed away.
///
/// <para>Work that names two hosts (a tab moved from one to the other) waits for both. An id a waiting item is about to make or
/// move is taken to be where that item puts it, so what follows it goes to the same queue.</para>
/// </summary>
internal sealed class HostQueues(Func<LayoutIdKind, string, string?> ownerOf)
{
    /// <summary>The queue of this computer's own desktops, and of what nobody knows.</summary>
    internal const string Here = "local";

    /// <summary>How long a restore waits for other hosts' unfinished writes. The listing of a host that comes back waits as long for what is left.</summary>
    internal static readonly TimeSpan OthersWait = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    /// <summary>The last item of each host, and whether it can be waiting for ANOTHER host (a move between two, or what follows one).</summary>
    private readonly Dictionary<string, (Task Task, bool Elsewhere)> _tails = new(StringComparer.Ordinal);
    private readonly Dictionary<(LayoutIdKind, string), (string Host, object Item)> _going = [];

    internal int Waiting { get { lock (_gate) return _tails.Count; } }

    internal static string KeyOf(string? host) =>
        string.IsNullOrWhiteSpace(host) || host.Equals(Here, StringComparison.OrdinalIgnoreCase)
            ? Here : DaemonDesktopBackend.WindowHostKey(host) ?? host;

    /// <summary>What <paramref name="host"/> still has to do, or null when nothing is waiting for it.</summary>
    internal Task? Unfinished(string? host)
    {
        lock (_gate) return _tails.TryGetValue(KeyOf(host), out var tail) ? tail.Task : null;
    }

    /// <summary>Queues <paramref name="work"/>, asked for by the message <paramref name="type"/>, behind what its hosts still have to do.</summary>
    internal Task Run(string type, JsonElement payload, Func<Task> work)
    {
        var names = Named(type, payload);
        lock (_gate)
        {
            var target = names.Host is { } given ? KeyOf(given) : names.Target is { } t ? Of(t) : null;
            var ids = names.Ids.Select(id => (Id: id, Host: Known(id))).ToList();
            target ??= ids.Select(i => i.Host).FirstOrDefault(h => h is not null) ?? Here;
            var hosts = ids.Select(i => i.Host).OfType<string>().Append(target).ToHashSet(StringComparer.Ordinal);
            // What the item moves to its target, and what nobody has heard of: it is about to be there.
            var item = new object();
            foreach (var (id, host) in ids)
                if (host is null || names.Moves) _going[id] = (target, item);
            return Append(hosts, item, work);
        }
    }

    /// <summary>
    /// Queues a read of everything behind this computer's writes, and behind what waits for another host for at most
    /// <see cref="OthersWait"/>: that is the other hosts' writes, and this computer's own once a move to one is ahead of them.
    /// </summary>
    internal Task RunRestore(Func<Task> work, TimeProvider time)
    {
        lock (_gate)
        {
            var (here, held) = _tails.GetValueOrDefault(Here, (Task.CompletedTask, false));
            var others = Task.WhenAll(_tails.Where(t => held || t.Key != Here).Select(t => t.Value.Task));
            var read = After(held ? Task.CompletedTask : here, async () =>
            {
                if (!others.IsCompleted) await Task.WhenAny(others, Task.Delay(OthersWait, time)).ConfigureAwait(false);
                await work().ConfigureAwait(false);
            });
            // What it did not wait for is still ahead of whatever is asked next.
            Put([Here], new object(), held ? Task.WhenAll(here, read) : read, held);
            return read;
        }
    }

    private Task Append(IReadOnlyCollection<string> hosts, object item, Func<Task> work)
    {
        var before = hosts.Select(h => _tails.GetValueOrDefault(h, (Task.CompletedTask, false))).ToList();
        var next = After(Task.WhenAll(before.Select(t => t.Item1)), work);
        Put(hosts, item, next, hosts.Count > 1 || before.Any(t => t.Item2));
        return next;
    }

    private static Task After(Task before, Func<Task> work) =>
        before.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();

    private void Put(IReadOnlyCollection<string> hosts, object item, Task tail, bool elsewhere)
    {
        foreach (var host in hosts) _tails[host] = (tail, elsewhere);
        _ = tail.ContinueWith(_ => Done(hosts, item, tail), CancellationToken.None,
            TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    private void Done(IReadOnlyCollection<string> hosts, object item, Task done)
    {
        lock (_gate)
        {
            foreach (var host in hosts)
                if (ReferenceEquals(_tails.GetValueOrDefault(host).Task, done)) _tails.Remove(host);
            foreach (var id in _going.Where(g => ReferenceEquals(g.Value.Item, item)).Select(g => g.Key).ToList()) _going.Remove(id);
        }
    }

    private string? Known((LayoutIdKind Kind, string Id) id) =>
        _going.TryGetValue(id, out var going) ? going.Host : ownerOf(id.Kind, id.Id);

    private string Of((LayoutIdKind, string) id) => Known(id) ?? Here;

    private sealed record Names(string? Host, (LayoutIdKind, string)? Target, IReadOnlyList<(LayoutIdKind, string)> Ids, bool Moves);

    /// <summary>Which desktops, tabs and attachments a message names, and whether it puts them on its desktop.</summary>
    private static Names Named(string type, JsonElement p)
    {
        (LayoutIdKind, string)? Id(LayoutIdKind kind, string name) =>
            p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } id ? (kind, id) : null;
        static IReadOnlyList<(LayoutIdKind, string)> List(params (LayoutIdKind, string)?[] ids) => [.. ids.OfType<(LayoutIdKind, string)>()];

        if (p.ValueKind != JsonValueKind.Object) return new(Here, null, [], Moves: false);
        var desktop = Id(LayoutIdKind.Desktop, "desktopId");
        switch (type)
        {
            case "desktop:create":
                return new(p.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : Here, null,
                    List(Id(LayoutIdKind.Desktop, "id")), Moves: true);
            // Which tab is in front is this window's own business, whoever owns the desktop.
            case "desktop:reorder" or "desktop:setActive":
                return new(Here, null, [], Moves: false);
            case "desktop:addProcess":
                var added = p.TryGetProperty("process", out var made) && made.ValueKind == JsonValueKind.Object
                    && made.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String && pid.GetString() is { Length: > 0 } id
                    ? (LayoutIdKind.Process, id) : ((LayoutIdKind, string)?)null;
                return new(null, desktop, List(desktop, added), Moves: true);
            case "desktop:moveProcess":
                var to = Id(LayoutIdKind.Desktop, "toDesktopId");
                return new(null, to, List(to, Id(LayoutIdKind.Process, "processId")), Moves: true);
            case "desktop:recordAttachment":
                return new(null, desktop, List(desktop, Id(LayoutIdKind.Attachment, "id")), Moves: true);
            case "desktop:forgetAttachment":
                return new(null, null, List(Id(LayoutIdKind.Attachment, "id")), Moves: false);
            case "desktop:close" or "desktop:reattach" or "desktop:rename" or "desktop:setHomeHost":
                var own = Id(LayoutIdKind.Desktop, "id");
                return new(null, own, List(own, Id(LayoutIdKind.Desktop, "replacementId")), Moves: false);
            default:
                return new(null, null, List(Id(LayoutIdKind.Process, "consoleId"), desktop, Id(LayoutIdKind.Process, "processId")), Moves: false);
        }
    }
}
