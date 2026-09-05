using System.Net.Sockets;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Thrown when the socket path a server would bind is already served by a LIVE daemon.
/// </summary>
internal sealed class SocketInUseException(string socketPath) : IOException(
    $"Another BeagleTerm session server is already listening on {socketPath}. " +
    "Connect to the running daemon instead of starting a second one " +
    "(stop it with --stop-local, or set BEAGLETERM_INSTANCE to get your own namespace).")
{
    public string SocketPath { get; } = socketPath;
}

/// <summary>
/// Decides whether a Unix socket file left on disk is a stale leftover (unlink it and bind) or a
/// live daemon's endpoint (refuse to start).
///
/// <para>
/// The unlink used to be unconditional, which made a second daemon a state-splitter rather than an
/// error. Two GUIs racing the discovery-then-spawn handshake — the dev backend, an installed app
/// and any other checkout share one discovery file on the <c>default</c> instance — each spawn a
/// daemon on the well-known path; the second deleted the first's socket, bound its own, and
/// overwrote the discovery file. The first daemon kept every PTY session, agent chat and runspace
/// it owned and became unreachable to any new connect: duplicate state, invisible, with no error
/// anywhere.
/// </para>
/// <para>
/// A completed <c>connect()</c> is the only proof that a socket file is live. The file outliving
/// its process is the normal case after a crash or a kill, which is why the unlink exists at all —
/// so this cannot simply refuse whenever the file is present.
/// </para>
/// </summary>
internal static class LocalSocketGuard
{
    /// <summary>
    /// How long the liveness probe waits for a connect. A Unix socket connect to a listening peer
    /// completes locally and immediately; anything slower is treated as "not listening" rather
    /// than blocking startup, because the false negative (unlinking a socket whose owner is
    /// wedged) is recoverable and a hung daemon boot is not.
    /// </summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Removes <paramref name="socketPath"/> iff nothing is listening on it.
    /// </summary>
    /// <exception cref="SocketInUseException">A live daemon holds the path.</exception>
    public static async Task ClearStaleOrThrowAsync(string socketPath, Action<string> log,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(socketPath)) return;

        if (await IsAliveAsync(socketPath, log, cancellationToken))
        {
            log($"Refusing to bind {socketPath}: a live daemon is already listening there");
            throw new SocketInUseException(socketPath);
        }

        log($"Removing stale socket {socketPath} (nothing accepted a connection on it)");
        File.Delete(socketPath);
    }

    /// <summary>
    /// Whether a Unix socket file has a listener behind it.
    ///
    /// <para>
    /// Connect-only, deliberately: the incumbent's <c>health</c> is a request like any other and
    /// can be queued behind a slow chain, so waiting for a health REPLY would report a busy daemon
    /// as dead — the exact conflation between "slow" and "gone" that the request heartbeat exists
    /// to remove. A completed connect proves a process is bound and accepting, which is all the
    /// unlink decision needs.
    /// </para>
    /// </summary>
    public static async Task<bool> IsAliveAsync(string socketPath, Action<string> log,
        CancellationToken cancellationToken)
    {
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token);
            return true;
        }
        catch (SocketException)
        {
            // ECONNREFUSED against a socket file whose owner is gone — the stale case.
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            log($"socket liveness probe on {socketPath} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
