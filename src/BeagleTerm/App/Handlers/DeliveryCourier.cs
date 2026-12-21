using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Carries messages between the hosts this window is connected to (docs/features/process-messaging.md, "Across hosts"; modelled in
/// tests/Statewalk/models/outbox-*.kdl). Each daemon keeps what it accepted for another host; this reads it there, hands it to
/// the other daemon and brings the answer back. It keeps no message and may stop at any step: the next pass, or another window, goes on.
///
/// <para>
/// It uses only bridges that are connected. It never opens one and never starts a server: a message is no reason to wake a
/// host. One pass at a time runs from one host to another; a pass that could not finish is tried again after
/// <see cref="FirstRetry"/>, doubling to <see cref="LastRetry"/>, and at once when a daemon says something new waits.
/// </para>
///
/// <para>
/// The phone service uses it as well, between hosts no window connects (<see cref="RemoteAccess.PhoneCourier"/>): each daemon decides that. It shows each
/// host a proof made from <paramref name="key"/>, which the window has told that host to expect (<see cref="Messaging.CourierProof"/>). It does
/// not carry to or from a daemon from before <c>delivery.*</c>, which takes messages from a window only.
/// </para>
/// </summary>
/// <param name="key">This computer's courier key: the window makes it, the phone service reads it.</param>
internal sealed class DeliveryCourier(WindowDeclaration window, string machineName, TimeProvider? time = null, Func<string?>? key = null) : IDisposable, IAsyncDisposable
{
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);
    /// <summary>The same machine id on two machines (a copied disk): nobody could say which of them a message is for.</summary>
    internal const string SameId = "same-id";
    private const string OldHost = "old:";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, End> _ends = new(StringComparer.Ordinal);
    private readonly Dictionary<(End From, End To), Runner> _pairs = [];
    private bool _disposed;

    /// <summary>How long <see cref="DisposeAsync"/> waits for the passes it cancelled and what they asked. Both end at once unless a bridge does not.</summary>
    internal static readonly TimeSpan DefaultStopWait = TimeSpan.FromSeconds(5);
    /// <summary><see cref="DefaultStopWait"/>; a test shortens it.</summary>
    internal TimeSpan StopWait { get; init; } = DefaultStopWait;
    /// <summary>
    /// The passes that run and the requests they have sent, and whether the courier is disposed: no pass starts any more. A pass that is
    /// cancelled, or has waited long enough, leaves its request behind, and the bridge may still be working on it. Under <see cref="_runningGate"/>.
    /// </summary>
    private readonly Dictionary<Task, string> _running = [];
    private bool _stopped;
    private readonly object _runningGate = new();

    /// <summary>One connected host. <c>Id</c> is null until its daemon has said it.</summary>
    private sealed class End(string key, ISessionBridge bridge, string label, IReadOnlyList<string> names, bool local)
    {
        public readonly string Key = key;
        public readonly ISessionBridge Bridge = bridge;
        public readonly string Label = label;
        public readonly IReadOnlyList<string> Names = names;
        /// <summary>Names no other host has: this computer's "local", another's bridge and connection key.</summary>
        public readonly IReadOnlyList<string> Exact = [.. names.Take(local ? 1 : 2)];
        public readonly CancellationTokenSource Gone = new();
        public string? Id;
        public string? Instance;
        /// <summary>Its daemon keeps messages and takes hand-overs; else it is reached through <c>msg.relay</c>.</summary>
        public bool Keeps;
        /// <summary>It also takes the answers and settings the user gave while it was away.</summary>
        public bool TakesGiven;
        public Runner? Introduce;
    }

    /// <summary>The bridge to <paramref name="host"/> (null for this computer) is connected; it replaces an earlier one.</summary>
    public void Attach(string? host, ISessionBridge bridge)
    {
        var key = host ?? "";
        End end;
        lock (_gate)
        {
            if (_disposed || (_ends.TryGetValue(key, out var was) && ReferenceEquals(was.Bridge, bridge))) return;
            if (was is not null) DropLocked(was);
            var names = MessageHosts.Names(host, machineName);
            _ends[key] = end = new End(key, bridge, MessageHosts.Label(host, machineName), names, host is null);
            end.Introduce = new Runner(ct => IntroduceAsync(end, ct), _time, end.Gone.Token, Start);
        }
        end.Introduce.Kick();
    }

    public void Detach(string? host, ISessionBridge bridge)
    {
        lock (_gate)
        {
            if (!_ends.TryGetValue(host ?? "", out var end) || !ReferenceEquals(end.Bridge, bridge)) return;
            DropLocked(end);
        }
        IntroduceAll();
    }

    /// <summary>
    /// The id of the daemon on <paramref name="host"/> (null for this computer): one host by every name it is reached by. Null while its
    /// daemon has not said it, for an older daemon, and while two machines have the same one (a copied disk).
    /// </summary>
    public string? HostIdOf(string? host)
    {
        lock (_gate)
            return _ends.TryGetValue(host ?? "", out var end) && end.Id is { } id && !id.StartsWith(OldHost, StringComparison.Ordinal)
                && !Clashes(_ends.Values.Where(e => e.Id == id)) ? id : null;
    }

    private void DropLocked(End end)
    {
        _ends.Remove(end.Key);
        foreach (var pair in _pairs.Keys.Where(p => p.From == end || p.To == end).ToList()) _pairs.Remove(pair);
        end.Gone.Cancel();
    }

    /// <summary><c>delivery.changed {toHosts}</c> from the daemon on <paramref name="host"/>: something new waits there.</summary>
    public void Changed(string? host, JsonElement p)
    {
        if (!p.TryGetProperty("toHosts", out var ids) || ids.ValueKind != JsonValueKind.Array) return;
        var to = ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).ToHashSet(StringComparer.Ordinal);
        List<Runner> kick;
        lock (_gate)
        {
            if (!_ends.TryGetValue(host ?? "", out var end) || end.Id is null) return;
            kick = [.. PairsLocked().Where(x => x.Key.From.Id == end.Id && to.Contains(x.Key.To.Id)).Select(x => x.Value)];
        }
        foreach (var runner in kick) runner.Kick();
    }

    /// <summary><c>delivery.windowGone</c>: the daemon on <paramref name="host"/> let only a window carry to or from some host, and none does now.</summary>
    public void WindowGone(string? host)
    {
        List<Runner> kick;
        lock (_gate)
        {
            if (!_ends.TryGetValue(host ?? "", out var end) || end.Id is null) return;
            kick = [.. PairsLocked().Where(x => x.Key.From.Id == end.Id || x.Key.To.Id == end.Id).Select(x => x.Value)];
        }
        foreach (var runner in kick) runner.Kick();
    }

    /// <summary><c>delivery.hostChanged</c>: the daemon on <paramref name="host"/> has a new id.</summary>
    public void HostChanged(string? host)
    {
        Runner? introduce;
        lock (_gate) introduce = _ends.GetValueOrDefault(host ?? "")?.Introduce;
        introduce?.Kick();
    }

    /// <summary>Cancels every pass, and none starts after it. One that runs may have left a request with its bridge: <see cref="DisposeAsync"/> waits for that.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var end in _ends.Values.ToList()) DropLocked(end);
        }
        lock (_runningGate) _stopped = true;
    }

    /// <summary><see cref="Dispose"/>, and returns once no pass runs and no bridge is busy with a request of one: nothing is asked of a host after it.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        try { await NothingRunsAsync().WaitAsync(StopWait).ConfigureAwait(false); }
        catch (TimeoutException) { Log($"disposed with these still running: {StillRunning()}"); }
        // Nothing here throws. Should something, the owner's cleanup goes on all the same.
        catch (Exception ex) { Log($"disposed; waiting for the passes failed: {ex.GetType().Name}"); }
    }

    /// <summary>Looks again after each wait: the request a pass had just sent is known at the latest when that pass ends, and no pass starts.</summary>
    private async Task NothingRunsAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_runningGate) running = [.. _running.Keys.Where(t => !t.IsCompleted)];
            if (running.Length == 0) return;
            // A request that fails or is cancelled has ended as well.
            foreach (var task in running) await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// What a bridge still holds when <see cref="StopWait"/> is over, by method and host. The owner ends that bridge next; the bridge
    /// ends what it holds (a failed or cancelled request), and nothing of the courier's waits for it then.
    /// </summary>
    internal string StillRunning()
    {
        lock (_runningGate)
            return string.Join(", ", _running.Where(r => !r.Key.IsCompleted).GroupBy(r => r.Value).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));
    }

    private void Start(Func<Task> run)
    {
        lock (_runningGate)
        {
            if (_stopped) return;
            TrackLocked(Task.Run(run, CancellationToken.None), "a pass");
        }
    }

    private void TrackLocked(Task task, string what)
    {
        if (task.IsCompleted) return;
        _running[task] = what;
        task.ContinueWith(ended => { _ = ended.Exception; lock (_runningGate) _running.Remove(ended); },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    // ---- who is here --------------------------------------------------------------------------

    /// <summary>Tells a daemon that this window carries and which hosts it reaches, and learns who the daemon is.</summary>
    private async Task<bool> IntroduceAsync(End end, CancellationToken ct)
    {
        List<object>? hosts;
        string? known;
        lock (_gate) (known, hosts) = (end.Id, end.Id is null ? null : HostsLocked(end));
        JsonRpcResponse r;
        for (var again = false; ; again = true)
        {
            var args = window.Params();
            if (hosts is not null) args["hosts"] = hosts;
            if (known is not null && key?.Invoke() is { } k)
            {
                var proof = Messaging.CourierProof.For(k, known);
                if (window.IsRemote) args["proof"] = proof;
                else args["phone"] = Messaging.CourierProof.Expected(proof);
            }
            r = await CallAsync(end, "delivery.courier", args, ct).ConfigureAwait(false);
            // The phone service's proof is made for one host: the refusal says which one this is (now).
            if (!window.IsRemote || again || Reason(r) != "not-window" || r.Error!.Data is not { ValueKind: JsonValueKind.Object } d
                || Text(d, "hostId") is not { } said || said == known) break;
            known = said;
        }
        string? id, instance = null;
        var keeps = !r.IsError;
        var takesGiven = keeps && r.Result is { ValueKind: JsonValueKind.Object } said2 && said2.TryGetProperty("given", out var g) && g.ValueKind == JsonValueKind.True;
        if (r.Error is { } error)
        {
            // Only a daemon that does not know the call is an older one; any other refusal is asked again.
            if (error.Code != -32601) return false;
            if (window.IsRemote) return true;
            id = OldHost + end.Label;
        }
        else
        {
            id = r.Result is { ValueKind: JsonValueKind.Object } o ? Text(o, "hostId") : null;
            instance = r.Result is { ValueKind: JsonValueKind.Object } o2 ? Text(o2, "daemonInstanceId") : null;
            if (id is null) return false;
        }
        bool isNew;
        List<Runner> carry = [];
        lock (_gate)
        {
            isNew = end.Id != id || end.Instance != instance;
            (end.Id, end.Instance, end.Keeps, end.TakesGiven) = (id, instance, keeps, takesGiven);
            // It has heard of every host: what waits there for one of them, and elsewhere for it, can go.
            if (!isNew && hosts is not null) carry = [.. PairsLocked().Where(x => x.Key.From == end).Select(x => x.Value)];
        }
        if (isNew) IntroduceAll();
        foreach (var runner in carry) runner.Kick();
        return true;
    }

    private void IntroduceAll()
    {
        List<Runner> all;
        lock (_gate) all = [.. _ends.Values.Where(e => e.Keeps || e.Id is null).Select(e => e.Introduce!)];
        foreach (var runner in all) runner.Kick();
    }

    /// <summary>
    /// The hosts, as <paramref name="told"/> is told of them. Machines with one id are each named as a host without an id is, so that what is sent to one
    /// of them meanwhile is kept for that one, whichever of them gets a new id. The id itself has the names of
    /// <paramref name="told"/> when it is one of them, else none.
    /// </summary>
    private List<object> HostsLocked(End told)
    {
        static object Row(string id, string label, IEnumerable<End> named, End which, string? problem) => new
        {
            hostId = id,
            label,
            exact = named.SelectMany(e => e.Exact).Distinct().ToArray(),
            names = named.SelectMany(e => e.Names).Distinct().ToArray(),
            takes = which.Keeps,
            given = which.TakesGiven,
            problem,
        };
        var hosts = new List<object>();
        foreach (var g in _ends.Values.Where(e => e.Id is not null).GroupBy(e => e.Id!))
        {
            var first = g.Contains(told) ? told : First(g);
            if (!Clashes(g)) { hosts.Add(Row(g.Key, First(g).Label, g, first, null)); continue; }
            hosts.Add(Row(g.Key, first.Label, g.Where(e => e == told), first, SameId));
            hosts.AddRange(g.Where(e => e != told).Select(e => Row(OldHost + e.Label, e.Label, [e], e, SameId)));
        }
        return hosts;
    }

    private static End First(IEnumerable<End> same) => same.OrderBy(e => e.Key, StringComparer.Ordinal).First();

    private static bool Clashes(IEnumerable<End> same) => same.Select(e => e.Instance).Distinct().Count() > 1;

    /// <summary>Every two hosts one of which can keep messages for the other. A host reached by two names counts once.</summary>
    private List<KeyValuePair<(End From, End To), Runner>> PairsLocked()
    {
        var hosts = _ends.Values.Where(e => e.Id is not null).GroupBy(e => e.Id).Where(g => !Clashes(g)).Select(First).ToList();
        var pairs = new List<KeyValuePair<(End, End), Runner>>();
        foreach (var from in hosts.Where(e => e.Keeps))
            foreach (var to in hosts.Where(e => e != from))
            {
                if (!_pairs.TryGetValue((from, to), out var runner))
                {
                    var both = CancellationTokenSource.CreateLinkedTokenSource(from.Gone.Token, to.Gone.Token);
                    _pairs[(from, to)] = runner = new Runner(ct => CarryAsync(from, to, ct), _time, both.Token, Start);
                }
                pairs.Add(new((from, to), runner));
            }
        return pairs;
    }

    // ---- carrying -----------------------------------------------------------------------------

    /// <summary>
    /// One pass from a host to another, through everything that waits. False: something still does, and is tried again later.
    /// A conversation that cannot go on holds up no other: what fails is set aside with what comes after it, and the pass reads on.
    /// It ends early only when one of the two hosts does not answer, or cannot take anything now.
    /// </summary>
    private async Task<bool> CarryAsync(End from, End to, CancellationToken ct)
    {
        // Such a daemon is sent a message once: not before it is known to answer.
        if (!to.Keeps && !await TakesAsync(to, ct).ConfigureAwait(false)) return false;
        // What could not be handed over now, and with it what comes after it in the same conversation.
        var stuck = new HashSet<string>(StringComparer.Ordinal);
        long read = 0;
        while (true)
        {
            var args = window.Params();
            args["toHost"] = to.Id;
            args["afterSeq"] = read;
            // Answers and settings as well, for a daemon that takes them: one from before them would refuse each, again and again.
            if (to.TakesGiven) args["given"] = true;
            var r = await CallAsync(from, "delivery.pending", args, ct).ConfigureAwait(false);
            if (r.IsError || r.Result is not { ValueKind: JsonValueKind.Object } list || !list.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array) return false;
            if (items.GetArrayLength() == 0) return stuck.Count == 0;

            foreach (var item in items.EnumerateArray())
            {
                if (Text(item, "id") is not { } id || !item.TryGetProperty("seq", out var seq)) return false;
                read = seq.GetInt64();
                if (Text(item, "after") is { } after && stuck.Contains(after)) { stuck.Add(id); continue; }
                var claimed = !to.Keeps || (item.TryGetProperty("claim", out var c) && c.ValueKind == JsonValueKind.True);
                if (claimed && !await ClaimAsync(from, id, ct).ConfigureAwait(false)) { stuck.Add(id); continue; }

                var handed = await HandOverAsync(from, to, id, item, list, claimed, ct).ConfigureAwait(false);
                // What the user gave is known there by its id, so one that was not answered is handed over again (DeliveryStore.OfferAgain).
                var again = handed is { Outcome: not null, Fault: Fault.Unknown } && Text(item, "kind") != "message";
                if (handed.Outcome is { } outcome)
                {
                    if (!await SettleAsync(from, id, outcome, ct).ConfigureAwait(false)) return false;
                    if (again) stuck.Add(id);
                }
                else
                {
                    stuck.Add(id);
                    if (claimed) await ReleaseAsync(from, id).ConfigureAwait(false);
                }
                if (handed.Fault == Fault.None) continue;
                // Whose fault was it? A daemon that takes nothing now keeps the rest waiting, and the item is not blamed.
                if (handed.Fault == Fault.Host || !await TakesAsync(to, ct).ConfigureAwait(false)) return false;
                if ((again || handed.Outcome is null) && !await SettleAsync(from, id, new { state = "failed" }, ct).ConfigureAwait(false)) return false;
            }
        }
    }

    private enum Fault
    {
        /// <summary>It was answered, or waits for something that comes by itself.</summary>
        None,
        /// <summary>The daemon takes nothing now.</summary>
        Host,
        /// <summary>No answer, or a failure: the daemon's or the item's, which <see cref="TakesAsync"/> tells apart.</summary>
        Unknown,
    }

    /// <summary>Hands an item over: the receiver's answer, or null when it gave none that counts and the item stays.</summary>
    private async Task<(object? Outcome, Fault Fault)> HandOverAsync(End from, End to, string id, JsonElement item, JsonElement list, bool claimed, CancellationToken ct)
    {
        Dictionary<string, object?>? args;
        if (to.Keeps)
        {
            args = window.Params();
            args["toHost"] = to.Id;
            // Where it comes from is the bridge it was read on, never something in the item.
            args["from"] = new { hostId = from.Id, label = from.Label };
            args["item"] = item;
            if (list.TryGetProperty("floor", out var floor)) args["floor"] = floor;
        }
        else if ((args = RelayArgs(from, item)) is null) return (null, Fault.None);

        JsonRpcResponse r;
        try { r = await CallAsync(to, to.Keeps ? "delivery.accept" : "msg.relay", args, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log($"{from.Label} -> {to.Label}: {id} was not answered ({ex.GetType().Name})");
            // It may have arrived, and it was claimed so that it is handed over once. Said even when the other host has just
            // gone: the sender's may still be there to hear it.
            if (claimed)
            {
                if (!ct.IsCancellationRequested) return (new { state = "uncertain" }, Fault.Unknown);
                await ReportAsync(from, id, new { state = "uncertain" }).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            return (null, Fault.Unknown);
        }
        if (!to.Keeps) return (RelayOutcome(r), Fault.None);
        if (!r.IsError)
            return r.Result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.Object
                ? (outcome, Fault.None) : (null, Fault.Unknown);
        var why = Reason(r);
        Log($"{from.Label} -> {to.Label}: {id} stays there ({why ?? r.Error!.Code.ToString()})");
        // Another machine answers at that address now.
        if (why == "wrong-host") to.Introduce!.Kick();
        return (null, why switch
        {
            "wrong-host" or "upgrading" or "window-open" => Fault.Host,
            "out-of-order" or "starting" or "unsupported" => Fault.None,
            _ => Fault.Unknown,
        });
    }

    /// <summary>Whether a daemon can take an item and save it now; of one that is too old to say, whether it answers at all.</summary>
    private async Task<bool> TakesAsync(End to, CancellationToken ct)
    {
        var args = window.Params();
        if (to.Keeps) (args["toHost"], args["check"]) = (to.Id, true);
        try
        {
            var r = await CallAsync(to, to.Keeps ? "delivery.accept" : "delivery.courier", args, ct).ConfigureAwait(false);
            return !to.Keeps || (r.Result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log($"{to.Label} does not answer ({ex.GetType().Name})");
            return false;
        }
    }

    /// <summary>The item as <c>msg.relay</c> takes it: the only way a daemon from before <c>delivery.*</c> does.</summary>
    private Dictionary<string, object?>? RelayArgs(End from, JsonElement item)
    {
        if (!item.TryGetProperty("body", out var body) || !item.TryGetProperty("actor", out var actor)) return null;
        var sender = new Dictionary<string, object?>(StringComparer.Ordinal) { ["host"] = from.Label };
        foreach (var name in new[] { "address", "processId", "paneId", "name" })
            if (Text(actor, name) is { } v) sender[name] = v;
        sender["verified"] = actor.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.True;
        var args = window.Params();
        args["from"] = sender;
        foreach (var name in new[] { "to", "text", "thread" })
            if (Text(body, name) is { } v) args[name] = v;
        if (Text(actor, "label") is { } label) args["label"] = label;
        return args;
    }

    private static object RelayOutcome(JsonRpcResponse r)
    {
        if (r.Error is { } error)
            return error.Code == -32601 ? new { state = "refused", reason = "unsupported", detail = (string?)null }
                : Reason(r) is { } why ? new { state = "refused", reason = why, detail = Candidates(error) }
                : new { state = "uncertain" };
        if (r.Result is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != 1) return new { state = "uncertain" };
        var first = results[0];
        return first.TryGetProperty("delivered", out var d) && d.ValueKind == JsonValueKind.True
            ? new { state = "delivered", address = Text(first, "address"), processId = Text(first, "processId"), messageId = Text(o, "messageId") }
            : new { state = "refused", reason = Text(first, "reason"), detail = (string?)null };
    }

    /// <summary>The right to hand an item over, which one courier gets once. False: somebody else has it, or nobody wants it any more.</summary>
    private async Task<bool> ClaimAsync(End from, string id, CancellationToken ct)
    {
        var claim = window.Params();
        claim["id"] = id;
        JsonRpcResponse granted;
        try { granted = await CallAsync(from, "delivery.claim", claim, from.Gone.Token).ConfigureAwait(false); }
        catch (Exception)
        {
            await ReleaseAsync(from, id).ConfigureAwait(false);
            throw;
        }
        if (granted.IsError || granted.Result is not { ValueKind: JsonValueKind.Object } g || !g.TryGetProperty("granted", out var yes)
            || yes.ValueKind != JsonValueKind.True) return false;
        if (!ct.IsCancellationRequested) return true;
        // Nothing was sent yet: it is anybody's again.
        await ReleaseAsync(from, id).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> SettleAsync(End from, string id, object outcome, CancellationToken ct)
    {
        var settle = window.Params();
        settle["id"] = id;
        settle["outcome"] = outcome;
        return !(await CallAsync(from, "delivery.settle", settle, ct).ConfigureAwait(false)).IsError;
    }

    private async Task ReleaseAsync(End from, string id)
    {
        var claim = window.Params();
        claim["id"] = id;
        claim["release"] = true;
        try { await CallAsync(from, "delivery.claim", claim, from.Gone.Token).ConfigureAwait(false); }
        catch (Exception ex) { Log($"{from.Label}: a claim was not released ({ex.GetType().Name})"); }
    }

    private async Task ReportAsync(End from, string id, object outcome)
    {
        var settle = window.Params();
        settle["id"] = id;
        settle["outcome"] = outcome;
        // Not told: that daemon finds out when this window's connection to it ends.
        try { await CallAsync(from, "delivery.settle", settle, from.Gone.Token).ConfigureAwait(false); }
        catch (Exception ex) { Log($"{from.Label}: {id} not reported ({ex.GetType().Name})"); }
    }

    private async Task<JsonRpcResponse> CallAsync(End end, string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        both.Token.ThrowIfCancellationRequested();
        var request = end.Bridge.SendRequestAsync(method, args, both.Token);
        lock (_runningGate) TrackLocked(request, $"{method} on {end.Label}");
        return await request.WaitAsync(both.Token).ConfigureAwait(false);
    }

    private static string? Text(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Reason(JsonRpcResponse r) => r.Error?.Data is { } d ? Text(d, "reason") : null;

    private static string? Candidates(JsonRpcError error) =>
        error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("candidates", out var c) && c.ValueKind == JsonValueKind.Array
            ? string.Join(", ", c.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Take(16).Select(e => e.GetString())) : null;

    private static void Log(string line) => DiagnosticLog.Log($"[DeliveryCourier] {line}");

    /// <summary>
    /// Runs <paramref name="pass"/> one at a time. A kick during a pass runs it once more after, and one during a wait ends the wait.
    /// A pass that returns false or throws is tried again, later each time.
    /// </summary>
    private sealed class Runner(Func<CancellationToken, Task<bool>> pass, TimeProvider time, CancellationToken stop, Action<Func<Task>> start)
    {
        private readonly object _gate = new();
        private bool _running, _again;
        private TaskCompletionSource? _wait;

        public void Kick()
        {
            lock (_gate)
            {
                if (stop.IsCancellationRequested) return;
                _again = true;
                if (_running) { _wait?.TrySetResult(); return; }
                _running = true;
            }
            start(RunAsync);
        }

        private async Task RunAsync()
        {
            var wait = FirstRetry;
            while (true)
            {
                lock (_gate) _again = false;
                bool done;
                try { done = await pass(stop).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (!stop.IsCancellationRequested) Log($"a pass failed: {ex.GetType().Name}");
                    done = false;
                }
                TaskCompletionSource asked;
                lock (_gate)
                {
                    if (stop.IsCancellationRequested) { _running = false; return; }
                    if (_again) continue;
                    if (done) { _running = false; return; }
                    _wait = asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                try { await asked.Task.WaitAsync(wait, time, stop).ConfigureAwait(false); }
                catch (TimeoutException) { }
                catch (OperationCanceledException) { }
                lock (_gate) _wait = null;
                wait = wait * 2 < LastRetry ? wait * 2 : LastRetry;
            }
        }
    }
}
