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
        if (result.Verdict(poller.Transport.ViaSsh) != "ok" || result.ExitCode != 0) return false;
        poller.Wake();
        bus?.Emit(EventTypes.FleetCancelled, EventSubject.None, new { allocationId = runId, machine, source = "tman", by = "user", why = "overuse" });
        return true;
    }

    public void Wake(string machine) => allocations.Poller(machine)?.Wake();

    public void Emit(string type, string? processId, object data) =>
        bus?.Emit(type, processId is null ? EventSubject.None : new EventSubject(processId), data);
}
