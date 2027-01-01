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
        if (_jobs is not { } jobs || jobs.Unfinished().Count == 0) return;
        var ct = _acceptCts!.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (jobs.Unfinished() is { Count: > 0 } left)
                {
                    foreach (var job in left) Recover(jobs, job);
                    await Task.Delay(LeftRetryEvery, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { ServerLog.Log($"jobs: the jobs of the server before this one were not all seen to: {ex.GetType().Name}: {ex.Message}", "jobs"); }
        }, CancellationToken.None);
    }

    private void Recover(JobKeeper jobs, JobRecord job)
    {
        if (job.Phase == JobPhase.Ending)
        {
            if (!job.By.Runs) _ = jobs.GoOn(job);
            return;
        }
        var id = job.ProcessId;
        if (_processHandler.Runs(id) == true)
        {
            jobs.TakeOver(job);
            return;
        }
        var operation = _operations.Get(OperationStore.IdForProcess(id));
        if (operation is { IsDone: true } && operation.ResourceId == id)
        {
            _ = jobs.Ended(operation); // one that an earlier server had announced already
            return;
        }
        // It is about to run again, or to answer; or it is another server's.
        if (operation is { IsDone: false } || job.By.Runs || !KnowsItsTerminals() || !_heldElsewhere.IsEmpty) return;
        var terminals = LeftRunning;
        if (terminals.Unnamed || terminals.StillRunning.Contains(id)) return;
        ServerLog.Log($"jobs: {id} ({job.Name}) ended with the server before this one, and nobody saw how", "jobs");
        Shutdown.OperationRelaunch.SayForgotten(_operations, id, DateTimeOffset.UtcNow, job.Name, job.Cwd);
    }
}
