using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>What this server does about the operations the one before it cut off (<see cref="Shutdown.OperationRelaunch"/>).</summary>
public sealed partial class SessionServer
{
    /// <summary>
    /// Reads what the server before this one recorded, and answers for the operations that do not run again. Before the
    /// first client is let in: one that waited for such an operation asks again the moment it can. Null when that could not be read.
    /// </summary>
    private IReadOnlyList<Shutdown.OperationRelaunch.Step>? SayWhatWasCutOff()
    {
        if (_processHandler.Ledger is not { } ledger) return [];
        try
        {
            // What still runs first, what this server holds after it (LeftRunning): one taken over in between is in the second.
            var left = LeftRunning;
            // Also while another server is handing its terminals over, or holds some, or the host has not been looked at since.
            var unnamed = left.Unnamed || !_heldElsewhere.IsEmpty || _hostScanDue || (AdoptsFromDonor && !_hasHandedTerminals);
            if (ledger.PendingRelaunches() is not { Count: > 0 } pending) return [];
            IReadOnlySet<string>? shown;
            try { shown = _desktopHandler.RecordedDaemonProcesses(); }
            catch (Exception ex)
            {
                ServerLog.Log($"operationRelaunch: desktops not read: {ex.GetType().Name}");
                shown = null;
            }
            var steps = Shutdown.OperationRelaunch.Plan(pending, shown, id => unnamed || left.StillRunning.Contains(id));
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
            IReadOnlyList<string> forgotten = [];
            var reported = false;
            try
            {
                while (true)
                {
                    if (steps is not null)
                    {
                        // One that was left to a window stays that, also when its tile is closed meanwhile.
                        var mine = steps.Where(s => open?.Contains(s.Decision.ProcessId) != false).ToList();
                        await BringBackAsync(ledger, mine, ct).ConfigureAwait(false);
                        open = mine.Where(s => s.Unsettled).Select(s => s.Decision.ProcessId).ToHashSet(StringComparer.Ordinal);
                    }
                    if (Environment.TickCount64 >= due)
                    {
                        if (!reported) ledger.ReportUntaken();
                        reported = true;
                        // Read again: what the pass above started is no longer on record.
                        if (SayWhatWasCutOff() is { } now)
                        {
                            var left = LeftRunning.StillRunning;
                            var gone = Shutdown.OperationRelaunch.GiveUp(ledger, now, _operations, left.Contains);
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
        if (!steps.Any(s => s.ByServer)) return;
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
        finally { await CleanupDisconnectedClientAsync(self.Client).ConfigureAwait(false); }
    }
}
