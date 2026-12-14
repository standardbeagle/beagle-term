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
    // Elsewhere: a forwarded waiter's release, pending until its grace runs out or the lease is asked about again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _pendingDrops = new(StringComparer.Ordinal);

    private void CancelDrop(string leaseId)
    {
        if (_pendingDrops.TryRemove(leaseId, out var cts)) { cts.Cancel(); cts.Dispose(); }
    }

    /// <summary>This daemon owns the table: the inventory's turn-taking machines, then the leases its last run held.</summary>
    private void TakeOwnership(FleetLeaseTable table)
    {
        foreach (var seed in _home.Seeds)
            if (!table.Resources.Any(r => string.Equals(r.Name, seed.Name, StringComparison.OrdinalIgnoreCase)))
                table.AddResource(seed);
        var records = _leaseFile?.Load() ?? [];
        var taken = records.Count == 0 ? 0 : table.Restore(records);
        if (records.Count > 0)
            ServerLog.Log($"fleet: took back {taken} of {records.Count} lease(s) from before this daemon started; each must be renewed within {FleetLeaseTable.RestoreGrace.TotalMinutes:0} min");
        if (_home.Declared) ServerLog.Log("fleet: this daemon owns the lease table (the inventory names this machine the hub)");
        _restored = true;
        Persist();
    }

    /// <summary>Writes the owner's leases down. Nothing until the previous set has been read back.</summary>
    private void Persist()
    {
        if (!_restored || _leaseFile is null || _table is null || !_home.Owns) return;
        lock (_persistGate) _leaseFile.Save(_table.Export());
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

    /// <summary>A client is gone: the queued leases it was waiting on expire within <see cref="WaiterGoneGrace"/> unless renewed.</summary>
    private void ForgetWaiter(string clientId)
    {
        var shortened = false;
        foreach (var (leaseId, waiter) in _waitingOn)
        {
            if (waiter != clientId || !_waitingOn.TryRemove(new KeyValuePair<string, string>(leaseId, waiter))) continue;
            if (_table?.ShortenQueued(leaseId, WaiterGoneGrace) == true) shortened = true;
        }
        if (shortened) Persist();

        foreach (var (leaseId, wait) in _forwardedWaits)
        {
            if (wait.ClientId != clientId || !_forwardedWaits.TryRemove(new KeyValuePair<string, (string, string)>(leaseId, wait))) continue;
            var cts = new CancellationTokenSource();
            CancelDrop(leaseId);
            _pendingDrops[leaseId] = cts;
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
