namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// Deterministic event-synchronization helpers for tests.
/// Replace Task.Delay / Thread.Sleep event-sync sites with subscribe-and-await
/// so tests fail fast with a descriptive message rather than silently timing out.
/// </summary>
internal static class EventWaiters
{
    /// <summary>
    /// Awaits a typed EventHandler event, optionally filtered by a predicate.
    /// Fails with TimeoutException if the event does not fire within <paramref name="timeout"/>.
    /// </summary>
    public static async Task<TArgs> WaitForEventAsync<TArgs>(
        Action<EventHandler<TArgs>> subscribe,
        Action<EventHandler<TArgs>> unsubscribe,
        Func<TArgs, bool> predicate,
        TimeSpan timeout,
        string description = "event")
    {
        var tcs = new TaskCompletionSource<TArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        EventHandler<TArgs> handler = (_, args) =>
        {
            if (predicate(args))
                tcs.TrySetResult(args);
        };

        subscribe(handler);
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            cts.Token.Register(() =>
                tcs.TrySetException(new TimeoutException(
                    $"Timed out waiting for {description} after {timeout}")));

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            unsubscribe(handler);
        }
    }

    /// <summary>
    /// Overload for events where all firings are relevant (no predicate needed).
    /// </summary>
    public static Task<TArgs> WaitForEventAsync<TArgs>(
        Action<EventHandler<TArgs>> subscribe,
        Action<EventHandler<TArgs>> unsubscribe,
        TimeSpan timeout,
        string description = "event")
        => WaitForEventAsync(subscribe, unsubscribe, _ => true, timeout, description);

    /// <summary>
    /// Polls <paramref name="condition"/> every <paramref name="pollInterval"/> until it returns
    /// true or <paramref name="timeout"/> elapses. Falls back to this when there is no
    /// observable event to subscribe to (e.g. checking a concurrent collection for membership).
    /// </summary>
    public static async Task WaitForConditionAsync(
        Func<bool> condition,
        TimeSpan timeout,
        string description = "condition",
        TimeSpan? pollInterval = null)
    {
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(25);
        var deadline = DateTime.UtcNow + timeout;

        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(
                    $"Timed out waiting for {description} after {timeout}");

            await Task.Delay(interval).ConfigureAwait(false);
        }
    }
}
