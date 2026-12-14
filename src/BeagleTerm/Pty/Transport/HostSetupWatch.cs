using System.Collections.Concurrent;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Asks a host that could not run the session server whether it can now, so a connection comes back by
/// itself once what was missing is installed. A deploy is never retried on a guess: the question is an
/// attach-only connect (one probe and the read-only <see cref="HostPreflight"/>), which uploads nothing,
/// writes nothing on the host and never prompts.
/// </summary>
/// <param name="ask">One attach-only connect: null when it reached a server, else its failure.</param>
/// <param name="resolved">The host can run the server now; called once, then the host is no longer watched.</param>
internal sealed class HostSetupWatch(
    Func<string, CancellationToken, Task<Exception?>> ask, Action<string> resolved, Func<TimeProvider> time, Action<string> log) : IDisposable
{
    internal static readonly TimeSpan Soon = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Later = TimeSpan.FromMinutes(5);

    /// <summary>How many quick checks come first: someone who just read the command is installing it now.</summary>
    internal const int SoonChecks = 10;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _watched = new(StringComparer.Ordinal);

    internal bool IsWatching(string key) => _watched.ContainsKey(key);

    /// <summary>Starts watching <paramref name="key"/>; one watch per host.</summary>
    public void Start(string key)
    {
        var cts = new CancellationTokenSource();
        if (!_watched.TryAdd(key, cts)) return;
        _ = RunAsync(key, cts);
    }

    /// <summary>The user is connecting, disconnected the host, or it is connected: the question is moot.</summary>
    public void Stop(string key)
    {
        if (_watched.TryRemove(key, out var cts)) cts.Cancel();
    }

    public void Dispose()
    {
        foreach (var key in _watched.Keys) Stop(key);
    }

    private async Task RunAsync(string key, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            for (var check = 1; ; check++)
            {
                await Task.Delay(check <= SoonChecks ? Soon : Later, time(), ct).ConfigureAwait(false);
                if (!CanRunNow(await ask(key, ct).ConfigureAwait(false)) || ct.IsCancellationRequested) continue;
                if (!_watched.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts))) return;
                log($"{key}: the host can run the session server now");
                resolved(key);
                return;
            }
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception ex) { log($"{key}: stopped asking whether the host is set up: {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            // Not disposed: Stop may be cancelling it at this moment, and it holds no timer.
            _watched.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
        }
    }

    /// <summary>
    /// A server answered, or the host was asked what it has and lacks nothing. A host that is down, refuses
    /// the credentials or was not asked (a stopped distro) proves nothing.
    /// </summary>
    internal static bool CanRunNow(Exception? failure) =>
        failure is null or ConnectionFailedException { Reason: ConnectionFailureReason.DaemonNotRunning, Stage: RemoteConnectionBase.AttachProbeStage };
}
