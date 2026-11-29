namespace BeagleTerm.Utilities;

/// <summary>
/// Observing a task nobody will await. A fault on a task that is never observed is raised as
/// <see cref="TaskScheduler.UnobservedTaskException"/> when it is collected, which reads as a crash
/// in the log of an unrelated moment. The transports had four hand-written copies of this; one of
/// them observed only on the timeout path and left a cancelled call's late fault unobserved.
/// </summary>
public static class TaskObservation
{
    /// <summary>Marks any fault of <paramref name="task"/> observed, whenever it happens.</summary>
    public static void ObserveFault(this Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        task.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
