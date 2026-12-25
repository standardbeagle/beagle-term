using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>What this server does about the operations the one before it cut off (<see cref="Shutdown.OperationRelaunch"/>).</summary>
public sealed partial class SessionServer
{
    /// <summary>The server that handed its terminals over to this one. What it recorded as cut off it ended itself.</summary>
    private volatile string? _donorInstanceId;

    /// <summary>
    /// Whether one that is on record as cut off may still run, as far as is known now: it has not answered, another server is
    /// still handing its terminals over or holds some, or the host has not been looked at since. Read BEFORE the records, and
    /// what clears last is read first: a terminal taken over meanwhile is then in this answer, or its record is gone.
    /// </summary>
    private Func<Shutdown.LedgerDecision, bool> MayStillRun()
    {
        var any = !_heldElsewhere.IsEmpty || (AdoptsFromDonor && !_hasHandedTerminals);
        var (scanDue, donor) = (_hostScanDue, _donorInstanceId);
        var left = LeftRunning;
        return d => any || left.Unnamed || (scanDue && d.Cut != donor) || left.StillRunning.Contains(d.ProcessId);
    }

    /// <summary>The operations this server is starting again now. One may wait long for an agent slot; the others don't wait for it.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _bringingBack = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads what the server before this one recorded, and answers for the operations that do not run again. Before the
    /// first client is let in: one that waited for such an operation asks again the moment it can. Null when that could not be read.
    /// </summary>
    private IReadOnlyList<Shutdown.OperationRelaunch.Step>? SayWhatWasCutOff()
    {
        if (_processHandler.Ledger is not { } ledger) return [];
        try
        {
            var mayRun = MayStillRun(); // before the records
            if (ledger.PendingRelaunches() is not { Count: > 0 } pending) return [];
            IReadOnlySet<string>? shown;
            try { shown = _desktopHandler.RecordedDaemonProcesses(); }
            catch (Exception ex)
            {
                ServerLog.Log($"operationRelaunch: desktops not read: {ex.GetType().Name}");
                shown = null;
            }
            var steps = Shutdown.OperationRelaunch.Plan(pending, shown, mayRun);
            Shutdown.OperationRelaunch.SayCutOff(ledger, steps, _operations);
            return steps;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"operationRelaunch: not read: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Brings back the operations of <paramref name="steps"/> that come back and that no window will, as the server itself:
    /// through its own <c>sm.connect</c> / <c>process.spawn</c>, then lets go of what it started the way a
    /// <c>bctl op start</c> does when it exits (released, not ended). One that may still run is settled once its terminal has
    /// answered, or is known to be gone. What nothing has brought back some minutes later is logged, with why, and whoever
    /// waits for it is told. Goes on until nobody waits for an answer.
    /// </summary>
    private void BringBackCutOperations(IReadOnlyList<Shutdown.OperationRelaunch.Step>? steps)
    {
        if (_processHandler.Ledger is not { } ledger) return;
        var ct = _acceptCts!.Token;
        _ = Task.Run(async () =>
        {
            var due = Environment.TickCount64 + (long)Shutdown.ShutdownLedger.UntakenReportAfter.TotalMilliseconds;
            HashSet<string>? open = null; // null: none has been decided yet
            var shownOnce = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<string> forgotten = [];
            var reported = false;
            try
            {
                while (true)
                {
                    if (steps is not null)
                    {
                        // One that a desktop showed is its window's, also when its tile is closed meanwhile.
                        shownOnce.UnionWith(steps.Where(s => s.Shown).Select(s => s.Decision.ProcessId));
                        var mine = steps.Where(s => open?.Contains(s.Decision.ProcessId) != false).ToList();
                        var starts = mine.Where(s => s.ByServer && !shownOnce.Contains(s.Decision.ProcessId)).ToList();
                        // An agent may wait for a slot, so each is on its own.
                        _ = BringBackAsync(ledger, [.. starts.Where(s => s.Decision.Back != Shutdown.ComesBack.Conversation)], ct);
                        foreach (var agent in starts.Where(s => s.Decision.Back == Shutdown.ComesBack.Conversation)) _ = BringBackAsync(ledger, [agent], ct);
                        open = mine.Where(s => s.Unsettled).Select(s => s.Decision.ProcessId).ToHashSet(StringComparer.Ordinal);
                    }
                    if (Environment.TickCount64 >= due)
                    {
                        if (!reported) ledger.ReportUntaken();
                        reported = true;
                        if (SayWhatWasCutOff() is { } now)
                        {
                            var left = LeftRunning.StillRunning;
                            var gone = Shutdown.OperationRelaunch.GiveUp(ledger, now, _operations, id => left.Contains(id) || _bringingBack.ContainsKey(id));
                            // Seen twice: a start takes the record a moment before it answers for the operation.
                            foreach (var id in gone.Intersect(forgotten)) Shutdown.OperationRelaunch.SayForgotten(_operations, id, DateTimeOffset.UtcNow);
                            forgotten = gone;
                            if (_operations.AwaitedProcesses().Count == 0) return;
                        }
                    }
                    var wait = open is { Count: 0 } && !reported ? TimeSpan.FromMilliseconds(Math.Max(1, due - Environment.TickCount64)) : LeftRetryEvery;
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    steps = SayWhatWasCutOff();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ServerLog.Log($"operationRelaunch: stopped: {ex.GetType().Name}: {ex.Message}"); }
        }, CancellationToken.None);
    }

    private async Task BringBackAsync(Shutdown.ShutdownLedger ledger, IReadOnlyList<Shutdown.OperationRelaunch.Step> steps, CancellationToken ct)
    {
        if (steps.Count == 0) return;
        foreach (var s in steps) _bringingBack[s.Decision.ProcessId] = 0;
        var self = new Shutdown.DaemonSelfClient(_callers);
        try
        {
            await Shutdown.OperationRelaunch.RunAsync(ledger, steps, async (method, p) =>
            {
                var (request, reply) = self.Make(method, p);
                await DispatchAsync(self.Client, request, ct).ConfigureAwait(false);
                return reply();
            }, id => _transcripts is { } t ? ProgramResumeStore.LoadAsync(t, id, ct) : Task.FromResult<ResumeCommand?>(null),
                _operations, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"operationRelaunch: failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            foreach (var s in steps) _bringingBack.TryRemove(s.Decision.ProcessId, out _);
            await CleanupDisconnectedClientAsync(self.Client).ConfigureAwait(false);
        }
    }
}
