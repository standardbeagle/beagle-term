using System.Collections.Concurrent;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The rules for a host that has stayed unreachable past the reconnect ramp: it is AWAY (asleep, off the network,
/// rebooting), which is ordinary, not a failure. One copy for every transport.
/// </summary>
internal static class AwayHostPolicy
{
    internal static readonly TimeSpan FirstProbe = TimeSpan.FromSeconds(30);

    /// <summary>The longest a host that came back waits to be noticed (before jitter).</summary>
    internal static readonly TimeSpan MaxProbe = TimeSpan.FromMinutes(5);

    /// <summary>Connects that join an away host bring its probe forward, but never closer to the last one than this.</summary>
    internal static readonly TimeSpan WakeFloor = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long to wait before away probe <paramref name="probe"/> (from 1): 30s doubling to five minutes, spread by
    /// ±20% (<paramref name="jitter"/> in [0, 1)) so several windows do not all dial a host the moment it wakes.
    /// </summary>
    internal static TimeSpan ProbeDelay(int probe, double jitter)
    {
        var seconds = Math.Min(MaxProbe.TotalSeconds, FirstProbe.TotalSeconds * Math.Pow(2, Math.Clamp(probe - 1, 0, 16)));
        return TimeSpan.FromSeconds(seconds * (0.8 + 0.4 * jitter));
    }

    /// <summary>
    /// Whether only a person can get past <paramref name="reason"/>, so trying again is pointless (or, for a refused
    /// sign-in, harmful: hosts lock accounts out). The loop stops and says so. Everything else, however it looks, is
    /// what an absent host looks like and is tried again.
    /// </summary>
    internal static bool NeedsUser(ConnectionFailureReason reason) => reason is
        ConnectionFailureReason.AuthFailed
        or ConnectionFailureReason.HostKeyNotTrusted
        or ConnectionFailureReason.ConfigInvalid
        or ConnectionFailureReason.ServerDataNewer
        or ConnectionFailureReason.HostSetupNeeded
        or ConnectionFailureReason.WslNotInstalled
        or ConnectionFailureReason.WslDistroMissing;
}

public abstract partial class RemoteConnectionManagerBase<TConn, TConfig>
{
    /// <summary>
    /// <see cref="ISessionBridgeManager.HostNeeded"/>. While it says yes, a host that outlasted
    /// the reconnect ramp goes on being probed with no end. Null (a manager nobody told, the web host's, whose own
    /// watch retries): the loop ends with the ramp, as a failure.
    /// </summary>
    public Func<string, bool>? HostNeeded { get; set; }

    /// <summary>Test seam: the spread of the away probes, in [0, 1).</summary>
    internal Func<double> AwayJitter { get; set; } = Random.Shared.NextDouble;

    // The reconnect loops in their away phase, by the loop's own CTS: a loop that was replaced must not make its
    // successor's attempts attach-only, nor remove the successor's entry.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _away = new();

    // When each host was last known to be there: the moment its connection dropped.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSeen = new();

    /// <summary>Whether <paramref name="key"/>'s live reconnect loop is in its away phase.</summary>
    internal bool IsAway(string key)
        => _away.TryGetValue(key, out var away)
           && _reconnectCts.TryGetValue(key, out var live) && ReferenceEquals(away, live);

    private void LeaveAway(string key, CancellationTokenSource loop)
        => ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_away)
            .Remove(new KeyValuePair<string, CancellationTokenSource>(key, loop));

    /// <summary>
    /// What a connect outside the reconnect loop may do to its host: beside the unattended probes of an away host it
    /// only ever attaches, as they do. It never deploys, starts or replaces a server, and never asks anybody for anything.
    /// </summary>
    private RemoteConnectPolicy PolicyFor(string key)
        => IsAway(key) ? RemoteConnectPolicy.AttachOnly : ConnectPolicy;

    /// <inheritdoc cref="ISessionBridgeManager.AskedFor"/>
    public bool AskedFor(string connectionKey)
        => !IsDisposed && _configs.TryGetValue(connectionKey, out var config)
           && StartReconnect(connectionKey, config, supersede: true, onlyIfAway: true);

    private ConnectionStateChangedEventArgs AwayState(string key, Exception? lastFailure) => new(
        key, ConnectionStateKind.Reconnecting,
        failureReason: (lastFailure as ConnectionFailedException)?.Reason,
        away: true,
        lastSeen: _lastSeen.TryGetValue(key, out var seen) ? seen : null);

    /// <summary>
    /// Waits out one away interval. A connect that joins the loop (<paramref name="wake"/>) brings the probe forward
    /// to <see cref="AwayHostPolicy.WakeFloor"/>: unlike the ramp's attempts these are unlimited, so every joiner may.
    /// </summary>
    private async Task WaitForAwayProbeAsync(int probe, Task wake, CancellationToken ct)
    {
        var started = BackoffTime.GetTimestamp();
        await DelayUnlessAsync(AwayHostPolicy.ProbeDelay(probe, AwayJitter()), wake, ct).ConfigureAwait(false);
        if (!wake.IsCompleted || ct.IsCancellationRequested) return;
        var left = AwayHostPolicy.WakeFloor - BackoffTime.GetElapsedTime(started);
        if (left > TimeSpan.Zero)
            await DelayUnlessAsync(left, new TaskCompletionSource().Task, ct).ConfigureAwait(false);
    }

    /// <summary>Waits <paramref name="delay"/> on <see cref="BackoffTime"/>, or until <paramref name="wake"/> or a cancel. Never throws.</summary>
    private async Task DelayUnlessAsync(TimeSpan delay, Task wake, CancellationToken ct)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = Task.Delay(delay, BackoffTime, delayCts.Token);
        await Task.WhenAny(waiting, wake).ConfigureAwait(false);
        delayCts.Cancel();
        // Observe the delay so a cancelled one is never an unobserved fault.
        try { await waiting.ConfigureAwait(false); } catch (OperationCanceledException) { }
    }
}
