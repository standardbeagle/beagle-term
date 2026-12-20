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
/// </summary>
internal sealed class DeliveryCourier(WindowDeclaration window, string machineName, TimeProvider? time = null) : IDisposable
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
            end.Introduce = new Runner(ct => IntroduceAsync(end, ct), _time, end.Gone.Token);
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

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var end in _ends.Values.ToList()) DropLocked(end);
        }
    }

    // ---- who is here --------------------------------------------------------------------------

    /// <summary>Tells a daemon that this window carries and which hosts it reaches, and learns who the daemon is.</summary>
    private async Task<bool> IntroduceAsync(End end, CancellationToken ct)
    {
        List<object>? hosts;
        lock (_gate) hosts = end.Id is null ? null : HostsLocked();
        var args = window.Params();
        if (hosts is not null) args["hosts"] = hosts;
        var r = await CallAsync(end, "delivery.courier", args, ct).ConfigureAwait(false);
        string? id, instance = null;
        var keeps = !r.IsError;
        if (r.Error is { } error)
        {
            // Only a daemon that does not know the call is an older one; any other refusal is asked again.
            if (error.Code != -32601) return false;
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
            (end.Id, end.Instance, end.Keeps) = (id, instance, keeps);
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

    private List<object> HostsLocked() =>
        [.. _ends.Values.Where(e => e.Id is not null).GroupBy(e => e.Id).Select(g => (object)new
        {
            hostId = g.Key,
            label = First(g).Label,
            exact = g.SelectMany(e => e.Exact).Distinct(),
            names = g.SelectMany(e => e.Names).Distinct(),
            takes = First(g).Keeps,
            problem = Clashes(g) ? SameId : null,
        })];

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
                    _pairs[(from, to)] = runner = new Runner(ct => CarryAsync(from, to, ct), _time, both.Token);
                }
                pairs.Add(new((from, to), runner));
            }
        return pairs;
    }

    // ---- carrying -----------------------------------------------------------------------------

    /// <summary>One pass from a host to another, until nothing waits. False: something still does, and is tried again later.</summary>
    private async Task<bool> CarryAsync(End from, End to, CancellationToken ct)
    {
        while (true)
        {
            var args = window.Params();
            args["toHost"] = to.Id;
            var r = await CallAsync(from, "delivery.pending", args, ct).ConfigureAwait(false);
            if (r.IsError || r.Result is not { ValueKind: JsonValueKind.Object } list || !list.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array) return false;
            if (items.GetArrayLength() == 0) return true;

            // What could not be handed over now, and with it what comes after it in the same conversation.
            var stuck = new HashSet<string>(StringComparer.Ordinal);
            var moved = false;
            foreach (var item in items.EnumerateArray())
            {
                if (Text(item, "id") is not { } id) continue;
                if (Text(item, "after") is { } after && stuck.Contains(after)) { stuck.Add(id); continue; }
                var outcome = to.Keeps ? await HandOverAsync(from, to, item, list, ct).ConfigureAwait(false)
                    : await RelayAsync(from, to, id, item, ct).ConfigureAwait(false);
                if (outcome is null) { stuck.Add(id); continue; }
                var settle = window.Params();
                settle["id"] = id;
                settle["outcome"] = outcome;
                if ((await CallAsync(from, "delivery.settle", settle, ct).ConfigureAwait(false)).IsError) return false;
                moved = true;
            }
            if (!moved) return false;
        }
    }

    /// <summary>Hands an item over; the receiver's answer, or null when it gave none that counts and the item stays.</summary>
    private async Task<object?> HandOverAsync(End from, End to, JsonElement item, JsonElement list, CancellationToken ct)
    {
        var args = window.Params();
        args["toHost"] = to.Id;
        // Where it comes from is the bridge it was read on, never something in the item.
        args["from"] = new { hostId = from.Id, label = from.Label };
        args["item"] = item;
        if (list.TryGetProperty("floor", out var floor)) args["floor"] = floor;
        var r = await CallAsync(to, "delivery.accept", args, ct).ConfigureAwait(false);
        if (!r.IsError) return r.Result is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.Object ? outcome : null;
        var why = Reason(r);
        Log($"{from.Label} -> {to.Label}: {Text(item, "id")} stays there ({why ?? r.Error!.Code.ToString()})");
        // Another machine answers at that address now.
        if (why == "wrong-host") to.Introduce!.Kick();
        return null;
    }

    /// <summary>
    /// Hands an item to a daemon that cannot tell a repeat: claimed first, so that no other window does, and then sent once. When
    /// the answer is lost nobody can say whether it arrived, and that is the outcome.
    /// </summary>
    private async Task<object?> RelayAsync(End from, End to, string id, JsonElement item, CancellationToken ct)
    {
        if (!item.TryGetProperty("body", out var body) || !item.TryGetProperty("actor", out var actor)) return null;
        var claim = window.Params();
        claim["id"] = id;
        JsonRpcResponse granted;
        try { granted = await CallAsync(from, "delivery.claim", claim, from.Gone.Token).ConfigureAwait(false); }
        catch (Exception)
        {
            await ReleaseAsync(from, claim).ConfigureAwait(false);
            throw;
        }
        if (granted.IsError || granted.Result is not { ValueKind: JsonValueKind.Object } g || !g.TryGetProperty("granted", out var yes)
            || yes.ValueKind != JsonValueKind.True) return null;

        var sender = new Dictionary<string, object?>(StringComparer.Ordinal) { ["host"] = from.Label };
        foreach (var name in new[] { "address", "processId", "paneId", "name" })
            if (Text(actor, name) is { } v) sender[name] = v;
        sender["verified"] = actor.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.True;
        var args = window.Params();
        args["from"] = sender;
        foreach (var name in new[] { "to", "text", "thread" })
            if (Text(body, name) is { } v) args[name] = v;
        if (Text(actor, "label") is { } label) args["label"] = label;

        // Nothing was sent yet: it is anybody's again.
        if (ct.IsCancellationRequested)
        {
            await ReleaseAsync(from, claim).ConfigureAwait(false);
            return null;
        }
        JsonRpcResponse r;
        // Reported even when its host has just gone: the sender's may still be there to hear it.
        try { r = await CallAsync(to, "msg.relay", args, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log($"{from.Label} -> {to.Label}: {id} may or may not have arrived ({ex.GetType().Name})");
            await ReportAsync(from, id, new { state = "uncertain" }).ConfigureAwait(false);
            return null;
        }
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

    private async Task ReleaseAsync(End from, Dictionary<string, object?> claim)
    {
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
        return await end.Bridge.SendRequestAsync(method, args, both.Token).WaitAsync(both.Token).ConfigureAwait(false);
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
    private sealed class Runner(Func<CancellationToken, Task<bool>> pass, TimeProvider time, CancellationToken stop)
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
            _ = Task.Run(RunAsync, CancellationToken.None);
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
