using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>The jobs of this server, and of the one before it (docs/features/job-endings.md).</summary>
public sealed partial class SessionServer
{
    private JobKeeper? _jobs;
    internal JobKeeper JobsForTests => _jobs!;

    private void WireJobs()
    {
        var jobs = _jobs = new JobKeeper(new JobStore(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, BeagleTermPaths.JobsFolderName)), _lifetimes.Store)
        {
            TmanOutcome = (label, ct) => _processHandler.Allocations?.EndOfRunAsync(label, ct) ?? Task.FromResult<BeagleTerm.Utilities.RunOutcome?>(null),
            ServerStopping = () => IsEnding,
            Left = (job, problem) => _hostNotices.JobLeft(job.ProcessId, job.Name, problem),
        };
        _processHandler.Jobs = _operationHandler.Jobs = jobs;
        var announce = _operations.Finished;
        _operations.Finished = operation =>
        {
            // First: whoever hears that it is over can ask what is kept of it.
            _ = jobs.Ended(operation);
            announce?.Invoke(operation);
        };
    }

    /// <summary>
    /// Sees to the jobs the server before this one left open: one that still runs is taken over, a handler that had begun goes on, and for
    /// one that is gone the handler begins. Goes on until each is one of these.
    /// </summary>
    private void StartJobRecovery()
    {
        if (_jobs is not { } jobs || (jobs.Unfinished(out var all).Count == 0 && all)) return;
        var ct = _acceptCts!.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (RecoverJobs()) await Task.Delay(LeftRetryEvery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ServerLog.Log($"jobs: the jobs of the server before this one were not all seen to: {ex.GetType().Name}: {ex.Message}", "jobs"); }
        }, CancellationToken.None);
    }

    /// <summary>One look at each of them. False when there are none, and the disk answered for all.</summary>
    internal bool RecoverJobs()
    {
        var left = _jobs!.Unfinished(out var all);
        foreach (var job in left) Recover(_jobs, job);
        return left.Count > 0 || !all;
    }

    private void Recover(JobKeeper jobs, JobRecord job)
    {
        var id = job.ProcessId;
        if (job.Phase == JobPhase.Running)
        {
            var answered = _operations.Get(OperationStore.IdForProcess(id));
            if (_processHandler.Runs(id) == true)
            {
                // One that was given up while it ran is not reported again when it ends, so it is looked after here until it has.
                if (answered is not { IsDone: true }) jobs.TakeOver(job);
                return;
            }
        }
        if (job.By.Runs) return;
        // That server is gone, so nobody writes this any more: what it did last counts, not what was read while it still worked.
        if (jobs.Find(id) is not { Open: true } now) return;
        if (now.Phase == JobPhase.Ending)
        {
            _ = jobs.GoOn(now);
            return;
        }
        var operation = _operations.Get(OperationStore.IdForProcess(id));
        var own = operation?.ResourceId == id ? operation : null;
        if (own is { IsDone: true, Cut: not { MayStillRun: true } })
        {
            _ = jobs.Ended(own); // one that an earlier server had announced already
            return;
        }
        // It is about to run again, or to answer; or it is another server's, or the host has not been looked at for it.
        if (own is { IsDone: false } || _hostScanDue || !KnowsItsTerminals() || !_heldElsewhere.IsEmpty) return;
        var terminals = LeftRunning;
        if (terminals.Unnamed || terminals.StillRunning.Contains(id) || _processHandler.Runs(id) == true) return;
        if (own is not null) _ = jobs.Ended(own, gone: true);
        else if (operation is not null || _operations.IsRedirected(OperationStore.IdForProcess(id))) _ = jobs.TakenBackAsync(id); // it ran again under another id
        else
        {
            ServerLog.Log($"jobs: {id} ({job.Name}) ended with the server before this one, and nobody saw how", "jobs");
            Shutdown.OperationRelaunch.SayForgotten(_operations, id, DateTimeOffset.UtcNow, job.Name, job.Cwd);
        }
    }
}
