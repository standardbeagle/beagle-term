using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>What this server does about the operations the one before it cut off (<see cref="Shutdown.OperationRelaunch"/>).</summary>
public sealed partial class SessionServer
{
    /// <summary>
    /// Reads what the server before this one recorded, and answers for the operations that do not run again. Before the
    /// first client is let in: one that waited for such an operation asks again the moment it can.
    /// </summary>
    private IReadOnlyList<Shutdown.OperationRelaunch.Step> SayWhatWasCutOff()
    {
        if (_processHandler.Ledger is not { } ledger) return [];
        try
        {
            // What still runs first, what this server holds after it (LeftRunning): one taken over in between is in the second.
            var left = LeftRunning;
            var unnamed = left.Unnamed || !_heldElsewhere.IsEmpty;
            ledger.DropStillRunning(id => _processHandler.TryGetLiveProcess(id, out _));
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
            return [];
        }
    }

    /// <summary>
    /// Brings back the operations of <paramref name="steps"/> that come back and that no window will, as the server itself:
    /// through its own <c>sm.connect</c> / <c>process.spawn</c>, then lets go of what it started the way a
    /// <c>bctl op start</c> does when it exits (released, not ended). What nothing has brought back some minutes later is
    /// logged, with why.
    /// </summary>
    private void BringBackCutOperations(IReadOnlyList<Shutdown.OperationRelaunch.Step> steps)
    {
        if (_processHandler.Ledger is not { } ledger) return;
        var ct = _acceptCts!.Token;
        _ = Task.Run(async () =>
        {
            // One that may still run is settled once its terminal has answered, or is known to be gone.
            while (true)
            {
                await BringBackAsync(ledger, steps, ct).ConfigureAwait(false);
                var open = steps.Where(s => s.Unsettled).Select(s => s.Decision.ProcessId).ToHashSet(StringComparer.Ordinal);
                if (open.Count == 0) return;
                try { await Task.Delay(LeftRetryEvery, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                steps = [.. SayWhatWasCutOff().Where(s => open.Contains(s.Decision.ProcessId))];
            }
        }, CancellationToken.None);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Shutdown.ShutdownLedger.UntakenReportAfter, ct).ConfigureAwait(false);
                Shutdown.OperationRelaunch.GiveUpOnWindows(ledger, SayWhatWasCutOff(), _operations);
                ledger.ReportUntaken();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ServerLog.Log($"shutdownLedger: untaken report failed: {ex.GetType().Name}"); }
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
