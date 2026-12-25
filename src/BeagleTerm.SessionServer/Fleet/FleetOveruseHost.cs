using System.Text.Json;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// <see cref="IFleetOveruseHost"/> over the daemon's own parts: the aggregator's snapshot, the process
/// index (activity), the message handler (the daemon's notes), the surface store (the question, a
/// daemon-owned card that also lists under To review), tman (<c>kill</c>), and the bus.
/// </summary>
internal sealed class FleetOveruseHost(
    FleetAllocations allocations,
    ProcessRpcHandler processes,
    MessageRpcHandler messages,
    SurfaceStore surfaces,
    EventBus? bus) : IFleetOveruseHost
{
    public FleetSnapshotWire Snapshot() => allocations.Build(0).Snapshot;

    public string? ActivityOf(string processId)
    {
        if (!processes.TryGetLiveProcess(processId, out var managed)) return null;
        try { return managed.CurrentActivity(DateTime.UtcNow)?.State ?? ActivityClassifier.Unknown; }
        catch (Exception) { return ActivityClassifier.Unknown; }
    }

    public string AgentOver(string processId) => processes.AgentOver(processId);

    public async Task<bool> SendAsync(string processId, string text, bool typed, CancellationToken ct) =>
        (await messages.SendFromDaemonAsync(processId, FleetOveruse.SenderName, text, typed, ct).ConfigureAwait(false)).Delivered;

    public bool Ask(OveruseQuestion q)
    {
        var data = JsonSerializer.SerializeToElement(new { markdown = q.Markdown });
        var actions = q.Choices.Select(c => new SurfaceAction(c.Id, c.Label, null, new SurfaceEffect("event", null, null), c.Style)).ToList();
        // The consent carrier: the daemon's own, which no emitter may update or close (SurfaceRpcHandler).
        var record = new SurfaceRecord(q.Id, q.OwnerProcessId, new SurfaceEmitter(UserConsent.Carrier, FleetOveruse.SenderName, null),
            UserConsent.Carrier, "markdown", q.Title, "panel", data, actions, "fresh", surfaces.NextSeq(), DateTime.UtcNow,
            q.Markdown.Length + 512);
        if (surfaces.Put(record, byUser: true) != SurfaceStore.PutResult.Ok) return false;
        // Waiting on the user: listed under the Inbox's To review until it is answered or withdrawn.
        surfaces.SetReview(q.OwnerProcessId, q.Id, _ => new SurfaceReview(SurfaceReview.Pending, DateTime.UtcNow, null, null));
        return true;
    }

    public void Withdraw(string ownerProcessId, string questionId) => surfaces.Remove(ownerProcessId, questionId, "answered");

    public async Task<bool> CancelRunAsync(string machine, string runId, CancellationToken ct)
    {
        if (allocations.Poller(machine) is not { } poller || !TmanExec.IsPlainWord(runId)) return false;
        var result = await TmanExec.RunAsync(poller.Transport, ["kill", runId, "--reason", "cancelled from BeagleTerm by user: over its booking"],
            FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (result.Verdict(poller.Transport.ViaSsh) != "ok") return false;
        var outcome = TmanExec.KillOutcome(result.ExitCode);
        if (outcome == TmanKillOutcome.Failed) return false;
        poller.Wake();
        // The user asked for the run to stop, and it has: it ended on its own before the kill landed. That is
        // what an older tman's exit 0 reported too; only the cancel event, which would say the user ended it, is skipped.
        if (outcome == TmanKillOutcome.NotLive) return true;
        bus?.Emit(EventTypes.FleetCancelled, EventSubject.None, new { allocationId = runId, machine, source = "tman", by = "user", why = "overuse" });
        return true;
    }

    public void Wake(string machine) => allocations.Poller(machine)?.Wake();

    public void Emit(string type, string? processId, object data) =>
        bus?.Emit(type, processId is null ? EventSubject.None : new EventSubject(processId), data);

    /// <summary>How long a trace may take: the run's host is read over ssh, and an ssh hop asks every host through the window.</summary>
    internal static readonly TimeSpan TraceTimeout = TimeSpan.FromSeconds(60);

    public async Task<OveruseTrace?> TraceAsync(string machine, string runId, CancellationToken ct)
    {
        if (allocations.ProvenanceHandler is not { } provenance) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TraceTimeout);
        BeagleTerm.SessionServer.Provenance.ProvenanceAnswer? answer;
        try { answer = (await provenance.OfAsync(machine, null, runId, relayed: true, cts.Token).ConfigureAwait(false)).Answer; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        if (answer?.Terminal is not { } t) return null;
        var how = "provenance:" + answer.Method;
        var name = t.Name ?? t.Agent;
        if (processes.TryGetLiveProcess(t.ProcessId, out _)) return new OveruseTrace(true, t.ProcessId, null, name, how);
        return t.HostKey is { } hk ? new OveruseTrace(false, t.AgentOver ?? t.ProcessId, hk, name, how) : null;
    }

    public async Task<TmanRunRecord?> EndOfAsync(string machine, string runId, CancellationToken ct)
    {
        if (allocations.Poller(machine) is not { } poller || !TmanExec.IsPlainWord(runId)) return null;
        var result = await TmanExec.RunAsync(poller.Transport, ["status", runId, "--json"], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (result.Verdict(poller.Transport.ViaSsh) != "ok" || result.ExitCode != 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(result.Stdout, new JsonDocumentOptions { MaxDepth = 32 });
            // The run's record (tman's own record file, PascalCase); a live run is no end, and Record says so with null.
            var end = TmanRunRecords.Record(doc.RootElement);
            return end is not null && end.Id == runId ? end : null;
        }
        catch (JsonException) { return null; }
    }

    public Task<bool?> SendRemoteAsync(string hostKey, string processId, string text, CancellationToken ct) =>
        messages.SendFromDaemonToHostAsync(hostKey, processId, FleetOveruse.SenderName, text, ct);

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>?> AncestorsAsync(string machine, IReadOnlyList<int> pids, CancellationToken ct)
    {
        // Core's one reader of a host's process chains, over the machine's own tman transport (FleetProvenanceSource).
        var chains = await new FleetProvenanceSource(allocations).ReadChainAsync(machine, pids, ct).ConfigureAwait(false);
        if (chains is null) return null;
        var byStart = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var chain in chains)
            if (chain.Count > 0) byStart.TryAdd(chain[0].Pid, chain.Select(step => step.Pid).ToList());
        return byStart;
    }

    /// <summary>Test seam: runs the scan (program, arguments, stdin) and returns its stdout, or null.</summary>
    internal Func<string, IReadOnlyList<string>, string, CancellationToken, Task<string?>> RunCaps { get; set; } =
        (file, args, stdin, ct) => BeagleTerm.SessionServer.Provenance.ProcChain.RunShAsync(file, args, stdin, FleetCaps.Timeout, ct);

    public async Task<(string Root, IReadOnlyList<string> Findings)?> ScanCapsAsync(string machine, string runId, CancellationToken ct)
    {
        if (allocations.Poller(machine) is not { } poller) return null;
        var run = poller.Last.Runs?.FirstOrDefault(r => r.Id == runId);
        // A plain absolute path only: it goes to the machine's shell as an argument.
        if (run?.ProjectRoot is not { } root || !TmanExec.IsPlainWord(root) || !root.StartsWith('/')) return null;
        if (poller.Transport.ShellFor(["-s", "--", root]) is not { } cmd) return null;
        var output = await RunCaps(cmd.File, cmd.Args, FleetCaps.Script, ct).ConfigureAwait(false);
        return output is null ? null : (root, FleetCaps.Parse(output));
    }

    public string Owner { get; } = OwnerName();

    /// <summary>This daemon's stable name for its bookings: its machine and its instance, as plain characters.</summary>
    private static string OwnerName()
    {
        var raw = Environment.MachineName + "." + BeagleTerm.Utilities.BeagleTermPaths.InstanceName;
        return new string(raw.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray());
    }

    public async Task<string?> RaiseBookingAsync(string machine, string? queue, int pid, double cores, long memMb, string incident, CancellationToken ct)
    {
        if (allocations.Poller(machine) is not { } poller || pid <= 0 || cores <= 0) return null;
        var args = new List<string>
        {
            "hold", "--wait", "--running", "--pid", pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--cores", ((int)Math.Ceiling(cores)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--label", FleetOveruse.IncidentLabel + "=" + incident, "--label", FleetOveruse.OwnerLabel + "=" + Owner, "--label", "kind=other",
        };
        if (memMb > 0) args.AddRange(["--mem", memMb.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (queue is { Length: > 0 } q && TmanExec.IsPlainWord(q)) args.AddRange(["--queue", q]);
        var result = await TmanExec.RunAsync(poller.Transport, args, FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (result.Verdict(poller.Transport.ViaSsh) != "ok" || result.ExitCode != 0) return null;
        poller.Wake();
        // `hold --wait` prints the hold's id and nothing else on stdout; anything else is not an id to release by.
        var id = result.Stdout.Trim();
        return id.Length >= 8 && TmanExec.IsPlainWord(id) && !id.Contains('/') ? id : null;
    }

    public async Task<bool> ReleaseBookingAsync(string machine, string holdId, CancellationToken ct)
    {
        if (allocations.Poller(machine) is not { } poller || holdId.Length < 8 || !TmanExec.IsPlainWord(holdId)) return false;
        var result = await TmanExec.RunAsync(poller.Transport, ["release", holdId, "--reason", "over-use ended"],
            FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (result.Verdict(poller.Transport.ViaSsh) != "ok") return false;
        var outcome = TmanExec.KillOutcome(result.ExitCode);
        if (outcome == TmanKillOutcome.Failed) return false;
        poller.Wake();
        // The user asked for the run to stop, and it has: it ended on its own before the kill landed. That is
        // what an older tman's exit 0 reported too; only the cancel event, which would say the user ended it, is skipped.
        if (outcome == TmanKillOutcome.NotLive) return true;
        return true;
    }
}
