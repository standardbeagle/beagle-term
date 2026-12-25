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
            if (ledger.PendingRelaunches() is not { Count: > 0 } pending) return [];
            IReadOnlySet<string>? shown;
            try { shown = _desktopHandler.RecordedDaemonProcesses(); }
            catch (Exception ex)
            {
                ServerLog.Log($"operationRelaunch: desktops not read: {ex.GetType().Name}");
                shown = null;
            }
            var steps = Shutdown.OperationRelaunch.Plan(pending, shown);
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
        }, CancellationToken.None);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Shutdown.ShutdownLedger.UntakenReportAfter, ct).ConfigureAwait(false);
                ledger.ReportUntaken();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ServerLog.Log($"shutdownLedger: untaken report failed: {ex.GetType().Name}"); }
        }, CancellationToken.None);
    }
}
