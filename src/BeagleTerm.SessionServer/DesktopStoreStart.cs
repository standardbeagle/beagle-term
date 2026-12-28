using BeagleTerm.Store;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Opens <c>desktops.db</c> for a server that is starting. What the user can clear (another program holds it, the folder or
/// the disk refuses writes) is waited for, saying so each time through <paramref name="say"/>, and the start goes on by itself
/// once it is gone. Whether a damaged file may be put aside is decided here: only by the server that owns the socket.
/// </summary>
/// <param name="socketPath">The socket this server will bind.</param>
/// <param name="successor">A live upgrade's: its donor still serves from the same file, so it never moves it and never waits.</param>
/// <param name="longest">How long to wait. Zero: one try.</param>
/// <param name="say">The problem, in the user's words, for whoever started this server. Repeated while waiting.</param>
internal sealed class DesktopStoreStart(string path, string socketPath, bool successor, TimeSpan longest, Action<string>? say)
{
    internal const string What = "saved desktops";

    /// <summary>A file someone holds has to be noticed as free by a person looking at the window, not by a tight loop.</summary>
    internal static readonly TimeSpan Between = TimeSpan.FromSeconds(2);

    /// <summary>Well inside the silence a window allows a starting server (<c>LocalSessionBridge.StartSilence</c>).</summary>
    internal static readonly TimeSpan SayAgain = TimeSpan.FromSeconds(15);

    /// <summary>An hour of a window that says why: after that the window offers to try again.</summary>
    internal static readonly TimeSpan LongestLocal = TimeSpan.FromHours(1);

    public static string DefaultPath => Path.Combine(BeagleTermPaths.DataDirectory, "desktops.db");

    /// <exception cref="StoreUnavailableException">It cannot be opened, and waiting is over or would not help.</exception>
    /// <exception cref="SocketInUseException">Another server serves this socket: this one is not needed.</exception>
    public async Task<(SessionStore Store, StoreRecovery? Recovered)> OpenAsync(CancellationToken ct = default)
    {
        var began = Environment.TickCount64;
        string? said = null;
        var saidAt = 0L;
        while (true)
        {
            StoreUnavailableException why;
            try
            {
                var opened = SessionStoreOpener.Open(path, What, MayMove, m => ServerLog.Log($"desktops: {m}"));
                if (said is not null) ServerLog.Log("desktops: the file can be used again; starting");
                return opened;
            }
            catch (StoreUnavailableException ex) { why = ex; }

            var now = Environment.TickCount64;
            var over = !why.CanPass || now - began >= longest.TotalMilliseconds;
            if (said != why.Message) ServerLog.Log($"desktops: {why.LogTag} {why.Message} ({why.InnerException?.GetType().Name}: {why.InnerException?.Message})");
            if (over || said != why.Message || now - saidAt >= SayAgain.TotalMilliseconds)
            {
                say?.Invoke(why.Message);
                (said, saidAt) = (why.Message, now);
            }
            if (over) throw why;
            await Task.Delay(Between, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Held while the file is moved, so no other server can begin to serve meanwhile. Null when it is not proved that this
    /// server is the only one: the file is then left alone.
    /// </summary>
    private IDisposable? MayMove()
    {
        if (successor) return null;
        PrivateDirectory.EnsureSocketDirectory(Path.GetDirectoryName(socketPath)!);
        var bind = LocalSocketGuard.LockForBindAsync(socketPath, LocalSocketGuard.BindLockTimeout, CancellationToken.None).GetAwaiter().GetResult();
        if (bind is null) return null;
        var mine = false;
        try
        {
            if (LocalSocketGuard.IsAliveAsync(socketPath, m => ServerLog.Log(m), CancellationToken.None).GetAwaiter().GetResult())
                throw new SocketInUseException(socketPath);
            // A daemon whose socket file was cleaned away still serves its terminals, and binds the path again within seconds.
            if (LocalServerDiscovery.ReadLive() is { } recorded && recorded.Pid != Environment.ProcessId
                && string.Equals(recorded.SocketPath, socketPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return null;
            mine = true;
            return bind;
        }
        finally { if (!mine) bind.Dispose(); }
    }
}
