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
    /// How long the liveness probe waits for a connect. A path with nobody behind it refuses at once, so one that
    /// neither connects nor refuses by then is a live daemon on a machine too busy to say so. It counts as alive: calling
    /// it stale unlinks the socket of the server that holds the user's terminals and starts a second one beside it.
    /// </summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long a server waits for another that is between its probe and its bind.</summary>
    internal static readonly TimeSpan BindLockTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Connects a server lets wait: after a crash it owns the socket for seconds before it accepts, and a full queue reads as "nobody there".</summary>
    internal const int Backlog = 128;

    /// <summary>
    /// Held from before the probe until the socket is bound. Without it two servers starting together can both find a dead
    /// one's file: the first removes it and binds, and the second then removes the FIRST one's socket. A crash always leaves
    /// that file, and a window closed and reopened during a slow start makes two servers.
    /// Null where the lock cannot work (an unwritable directory): the bind says why.
    /// </summary>
    /// <exception cref="SocketInUseException">Another server held it throughout: it is starting, so this one is not needed.</exception>
    public static async Task<IDisposable?> LockForBindAsync(string socketPath, TimeSpan timeout, CancellationToken ct)
    {
        var until = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            try { return new FileStream(socketPath + ".bind", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or PathTooLongException) { return null; }
            catch (IOException) when (Environment.TickCount64 < until) { await Task.Delay(50, ct).ConfigureAwait(false); }
            catch (IOException) { throw new SocketInUseException(socketPath); }
        }
    }

    /// <summary>How long a starting local server waits for a recorded, live daemon whose socket file has gone to bind it again.</summary>
    internal static TimeSpan RecordedRestoreWait { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>
    /// A missing socket file is not proof that nobody serves the path: its directory can be cleaned under a running
    /// daemon, which then binds the path again within a few seconds (<c>SessionServer.CheckEndpointAsync</c>). When the
    /// discovery entry names a live daemon for this path, a starting server waits for that before it binds — binding
    /// first is what made two daemons for one instance on a Windows tablet, the first unreachable with a terminal in it.
    /// Returns once the path is back (the caller's stale check then refuses), the recorded daemon is gone, or the wait is
    /// over (a build from before the re-bind: logged, and the server starts beside it as it always did).
    /// </summary>
    public static async Task WaitForRecordedDaemonAsync(string socketPath, Action<string> log, CancellationToken ct)
    {
        if (File.Exists(socketPath)) return;
        if (BeagleTerm.Utilities.LocalServerDiscovery.ReadLive() is not { } recorded
            || recorded.Pid == Environment.ProcessId
            || !string.Equals(recorded.SocketPath, socketPath, StringComparison.OrdinalIgnoreCase))
            return;
        log($"The recorded daemon (pid {recorded.Pid}) is running but its socket {socketPath} has gone; " +
            $"waiting up to {RecordedRestoreWait.TotalSeconds:0}s for it to bind the path again");
        var until = Environment.TickCount64 + (long)RecordedRestoreWait.TotalMilliseconds;
        while (Environment.TickCount64 < until)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            if (File.Exists(socketPath) || !BeagleTerm.Utilities.LocalServerDiscovery.IsAlive(recorded)) return;
        }
        log($"The recorded daemon (pid {recorded.Pid}) did not bind {socketPath} again (a build from before it could); " +
            "starting beside it. It keeps the terminals it runs, and no new client can reach it: stop that process to retire it");
    }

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
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex)
        {
            log($"socket liveness probe on {socketPath} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
