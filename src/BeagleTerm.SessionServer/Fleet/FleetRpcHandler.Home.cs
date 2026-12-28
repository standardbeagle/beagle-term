using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The owner's half that does not need a window: taking the table on (its resources and the leases a
/// previous owner wrote down), writing the leases down on every change, and dropping a waiter's place
/// when the client that waited on it is gone.
/// </summary>
internal sealed partial class FleetRpcHandler
{
    private readonly object _persistGate = new();
    // Owner: a waiter's untie-and-shorten against a renew's renew-and-tie (ForgetWaiter, fleet.renew).
    private readonly object _waiterGate = new();
    // Elsewhere: a forwarded waiter's release, pending until its grace runs out or the lease is asked about again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _pendingDrops = new(StringComparer.Ordinal);

    private void CancelDrop(string leaseId)
    {
        if (_pendingDrops.TryRemove(leaseId, out var cts)) { cts.Cancel(); cts.Dispose(); }
    }

    /// <summary>
    /// Completes once the owner has taken its table on (<see cref="TakeOwnership"/>). A request the owner
    /// answers waits for it, not only for <see cref="FleetHome.Decided"/>: when the decision is made in the
    /// background (a hub found by address), the requests that waited for it and this take-over all resume at
    /// once, and a renew that ran first was told <c>not-found</c> about a lease the file was about to give
    /// back, while a new request took the machine its restored holder still held.
    /// </summary>
    private readonly TaskCompletionSource _taken = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>This daemon owns the table: the inventory's turn-taking machines, then the leases its last run held.</summary>
    private void TakeOwnership(FleetLeaseTable table)
    {
        try
        {
            foreach (var seed in _home.Seeds)
                if (!table.Resources.Any(r => string.Equals(r.Name, seed.Name, StringComparison.OrdinalIgnoreCase)))
                    table.AddResource(seed);
#if STATEWALK_SEAMS
            StatewalkSeams.At("fleet.own.beforeRestore");
#endif
            var records = _displaced ? [] : _leaseFile?.Load() ?? []; // displaced before it was decided: they are the other daemon's
            var taken = records.Count == 0 ? 0 : table.Restore(records);
            if (records.Count > 0)
                ServerLog.Log($"fleet: took back {taken} of {records.Count} lease(s) from before this daemon started; each must be renewed within {FleetLeaseTable.RestoreGrace.TotalMinutes:0} min");
            if (_home.Declared) ServerLog.Log("fleet: this daemon owns the lease table (the inventory names this machine the hub)");
            _restored = true;
            Persist();
        }
        finally
        {
            _taken.TrySetResult();
        }
    }

    /// <summary>The next daemon reads the lease file, and writes it from then on (guarded by <see cref="_persistGate"/>).</summary>
    private bool _writesHeld;

    /// <summary>
    /// Before the next daemon of a live upgrade reads the lease file: everything is in it, and nothing here writes it any more. What
    /// still changes here (a connection that ends shortens the lease it waited for) would put this older table over that daemon's.
    /// </summary>
    /// <returns>False: the file did not take the last write, so nothing may be handed over by it. It is still written.</returns>
    internal bool HoldWrites()
    {
        lock (_persistGate)
        {
            if (!Persist()) return false;
            _owedNotes.Clear();
            _writesHeld = true;
            return true;
        }
    }

    string? IHandoverParticipant.HoldWrites() => HoldWrites() ? null : "the machine leases could not be saved";

    /// <summary>The live upgrade failed and this daemon carries on: the file gets what changed meanwhile, whatever is in it now.</summary>
    public void ResumeWrites()
    {
        lock (_persistGate)
        {
            if (!_writesHeld) return;
            _writesHeld = false;
            if (!_displaced) _owedNotes.Clear(); // the whole table goes into the file, without what ended
        }
        Persist();
    }

    /// <summary>
    /// Writes the owner's leases down. Nothing until the previous set has been read back, or while the file is another daemon's. Once
    /// that is for good (<see cref="GiveUp"/>), only notes for that daemon.
    /// </summary>
    /// <returns>False only when the file refused what it was given.</returns>
    private bool Persist()
    {
        if (!_restored || _leaseFile is null || _table is null || !_home.Owns) return true;
        lock (_persistGate) return _displaced ? SendNotes() : _writesHeld || _leaseFile.Save(_table.Export());
    }

    private static bool WhileConnected(JsonRpcRequest request) => request.GetParam("whileConnected") is { ValueKind: JsonValueKind.True };

    /// <summary>
    /// Owner: a waiter that asked (<c>whileConnected: true</c>) has its queued lease tied to its connection;
    /// any other answer about the lease unties it. A lease from a window's relay is never tied: the
    /// window's connection is not the waiter's.
    /// </summary>
    private void BindWaiter(ServerClient client, JsonRpcRequest request, FleetLeaseView lease)
    {
        if (lease.State == "queued" && WhileConnected(request) && request.GetParam("onBehalfOf") is null)
            _waitingOn[lease.Id] = client.Id;
        else
            _waitingOn.TryRemove(lease.Id, out _);
    }

    /// <summary>
    /// A client is gone: the queued leases it was waiting on expire within <see cref="WaiterGoneGrace"/> unless renewed.
    /// Untying and shortening are one step under <see cref="_waiterGate"/>, with a renew's renew-and-tie the other:
    /// a renew from the waiter's new connection that landed between them had its TTL cut back to the grace, and
    /// its long poll (25 s, longer than the grace) then watched the lease expire under it.
    /// </summary>
    private void ForgetWaiter(string clientId)
    {
        var shortened = false;
        foreach (var (leaseId, waiter) in _waitingOn)
        {
            if (waiter != clientId) continue;
            lock (_waiterGate)
            {
                if (!_waitingOn.TryRemove(new KeyValuePair<string, string>(leaseId, waiter))) continue;
#if STATEWALK_SEAMS
                StatewalkSeams.At("fleet.waiter.untied");
#endif
                if (_table?.ShortenQueued(leaseId, WaiterGoneGrace) == true) shortened = true;
            }
        }
        if (shortened) Persist();

        foreach (var (leaseId, wait) in _forwardedWaits)
        {
            if (wait.ClientId != clientId) continue;
            CancellationTokenSource cts;
            // Against TieForwardedWait: the waiter's new connection either ties the lease first (this finds it
            // tied to that one and leaves it) or calls this drop off once it is pending, never in between.
            lock (_waiterGate)
            {
                if (!_forwardedWaits.TryRemove(new KeyValuePair<string, (string, string)>(leaseId, wait))) continue;
                cts = new CancellationTokenSource();
                CancelDrop(leaseId);
                _pendingDrops[leaseId] = cts;
            }
            _ = DropForwardedWaitAsync(leaseId, wait.ProcessId, cts.Token);
        }
    }

    /// <summary>Elsewhere: after the grace, gives the place up on the owner — unless the lease was asked about again meanwhile.</summary>
    private async Task DropForwardedWaitAsync(string leaseId, string processId, CancellationToken ct)
    {
        try { await Task.Delay(WaiterGoneGrace, _time, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (!_pendingDrops.TryGetValue(leaseId, out var mine) || mine.Token != ct
            || !_pendingDrops.TryRemove(new KeyValuePair<string, CancellationTokenSource>(leaseId, mine))) return;
        mine.Dispose();
        var answer = await ForwardAsync("fleet.release", new JsonObject { ["leaseId"] = leaseId }, processId, null,
            ForwardTimeout, CancellationToken.None).ConfigureAwait(false);
        if (answer is { Ok: true }) Track(processId, "fleet.release", new JsonObject { ["leaseId"] = leaseId }, answer.Result);
        else ServerLog.Log($"fleet: the waiter on {leaseId} left; giving its place up was not delivered ({answer?.Reason ?? "no-window"}); it expires by TTL");
    }

    /// <summary>Elsewhere: <paramref name="clientId"/> waits on <paramref name="leaseId"/> now; a drop the waiter before it left is called off.</summary>
    private void TieForwardedWait(string leaseId, string clientId, string processId)
    {
        lock (_waiterGate)
        {
            _forwardedWaits[leaseId] = (clientId, processId);
            CancelDrop(leaseId);
        }
    }

    /// <summary>Elsewhere: what a forwarded lease or renew said about a waiter that asked to be tied to its connection.</summary>
    private void TrackWait(string clientId, string processId, string method, JsonRpcRequest request, JsonElement? result)
    {
        if (method is not ("fleet.lease" or "fleet.renew" or "fleet.release")) return;
        if (method == "fleet.release")
            foreach (var released in ReleasedIds(result))
            {
                // A release with no id ({only}) names the lease it ended only in its answer.
                CancelDrop(released);
                _forwardedWaits.TryRemove(released, out _);
            }
        string? leaseId = request.GetStringParam("leaseId");
        string? state = null;
        if (result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("lease", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            if (l.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) leaseId = id.GetString();
            if (l.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String) state = st.GetString();
        }
        if (string.IsNullOrEmpty(leaseId)) return;
        CancelDrop(leaseId);
        if (method != "fleet.release" && state == "queued" && WhileConnected(request)) _forwardedWaits[leaseId] = (clientId, processId);
        else _forwardedWaits.TryRemove(leaseId, out _);
    }
}
