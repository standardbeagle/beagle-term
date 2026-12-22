using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace BeagleTerm.Utilities;

/// <summary>
/// Discovery handshake for the persistent local SessionServer (<c>--local</c> mode).
///
/// The server records its Unix domain socket path + PID to a well-known per-user file so the GUI
/// can RECONNECT to a surviving local daemon after a restart — the tmux contract — instead
/// of spawning a fresh server (and losing all session state) on every launch. This mirrors
/// the well-known-socket + PID-file discovery the WSL/SSH daemons already use. The recorded PID
/// lets a fresh GUI tell a live daemon from a stale entry; a connect + health probe is the
/// authoritative liveness check on top of that.
///
/// <para>
/// <b>A PID alone is not an identity.</b> After a daemon crashes its PID is free, and the OS
/// hands it to the next process that asks. A bare PID check then reports the stale entry as
/// live: every launch fails to connect until someone deletes the file by hand, and
/// <c>--stop-local</c> kills an unrelated process tree. The file therefore also records the
/// daemon's process START TIME, and a PID whose start time does not match the record is treated
/// as a different process. Files written before the field existed fall back to the PID check.
/// </para>
/// </summary>
public static class LocalServerDiscovery
{
    /// <summary>
    /// Well-known file holding "{socketPath}\n{pid}\n{startTimeUtcTicks}" (the third line is
    /// optional for files written by older builds). Lives in the same per-user runtime dir as the
    /// session-server sockets (<c>$XDG_RUNTIME_DIR/beagle-term</c> or <c>{TEMP}/beagle-term-{user}</c>).
    /// </summary>
    public static string FilePath =>
        Path.ChangeExtension(SocketPath, ".info");

    /// <summary>
    /// The socket the production local daemon binds (SessionServer's port-0 seed, <c>local-server</c>). Needed by a
    /// caller that lost the bind race and found nobody in discovery: it still knows WHERE the holder listens.
    /// </summary>
    public static string SocketPath => SocketPathBuilder.Build("local-server");

    /// <summary>
    /// Names a discovery file can have in a runtime directory. <c>local-server.info</c> is the
    /// natural one, but <see cref="SocketPathBuilder.Build"/> replaces the NAME with a digest of
    /// itself once the path would exceed the <c>sun_path</c> budget (a long TEMP, a long user
    /// name), so on such a host the file is called something else entirely. Enumerating with the
    /// literal name meant <see cref="FindAll"/> and <see cref="StopAll"/> saw no daemon at all on
    /// exactly those machines. Derived, never spelled out.
    /// </summary>
    private static IEnumerable<string> DiscoveryFileNames()
    {
        var derived = Path.GetFileName(FilePath);
        yield return derived;
        // A sibling namespace may have a shorter base dir than ours and so have kept the natural
        // name (or the reverse). Both are cheap File.Exists checks.
        if (!string.Equals(derived, "local-server.info", StringComparison.OrdinalIgnoreCase))
            yield return "local-server.info";
    }

    /// <summary>
    /// Slack allowed between the recorded and observed start time. Start times are read from the
    /// kernel and should agree exactly, but they pass through two clock conversions and, on
    /// Windows, a FILETIME with its own rounding; a couple of seconds is far below any plausible
    /// gap between one process exiting and another reusing its PID.
    /// </summary>
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>A discovered, still-running local server endpoint.</summary>
    /// <param name="StartTimeUtcTicks">
    /// The daemon's process start time as UTC ticks, or null for a file written by a build that did
    /// not record it.
    /// </param>
    public sealed record Endpoint(string SocketPath, int Pid, long? StartTimeUtcTicks = null);

    /// <summary>
    /// Records the running server's socket path + this process's PID and start time. Throws when it could not be
    /// written: the caller says so where someone will read it (the daemon's log), since a daemon nobody can discover is
    /// a daemon every reader below takes for "none".
    /// </summary>
    /// <remarks>
    /// The replace is retried. On Windows a rename over a file another process has open without delete sharing fails
    /// (a reader in <see cref="ReadLiveFrom"/>, which every <c>--stop-local</c> and window start runs; the indexer; the
    /// scanner), and the moment a live upgrade's successor publishes itself is exactly when the upgrade's own
    /// requester reads every entry. One attempt made the entry the donor's for good.
    /// </remarks>
    public static void Write(string socketPath)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var pid = Environment.ProcessId;
        var body = ProcessStartTicks(pid) is { } startTicks
            ? $"{socketPath}\n{pid}\n{startTicks}"
            : $"{socketPath}\n{pid}";

        // Write atomically via temp + rename so a concurrent reader (a second GUI probing for a
        // live daemon) never observes a half-written entry (e.g. a socket path with no PID line).
        var tmp = $"{path}.{pid}.tmp";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                OwnerOnlyFile.WriteAllText(tmp, body);
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < WriteAttempts)
            {
                Thread.Sleep(WriteRetryDelayMs);
            }
            catch
            {
                try { File.Delete(tmp); } catch { /* best effort */ }
                throw;
            }
        }
    }

    private const int WriteAttempts = 20;
    private const int WriteRetryDelayMs = 100;

    /// <summary>
    /// Makes the discovery entry name THIS process on <paramref name="socketPath"/>, rewriting it when it names
    /// anything else. Returns what it replaced (the pid the entry named, or -1 for none) when it rewrote it, null when it
    /// already named this process. Only the daemon serving the socket may call it: it is the one process that knows the
    /// entry should name it.
    /// </summary>
    public static int? EnsurePublished(string socketPath)
    {
        int? named = null;
        try
        {
            var parts = File.Exists(FilePath)
                ? File.ReadAllText(FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                : [];
            if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out var pid))
            {
                named = pid;
                if (pid == Environment.ProcessId
                    && string.Equals(parts[0].Trim(), socketPath, StringComparison.OrdinalIgnoreCase))
                    return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable now (a writer mid-rename): rewrite it; the write retries its own way through that.
        }
        Write(socketPath);
        return named ?? -1;
    }

    /// <summary>
    /// The pid the discovery entry names for <paramref name="socketPath"/>, or null when there is no readable entry or it
    /// names another path. No liveness check: the daemon serving the socket asks this to learn whether someone else
    /// claims its path (and then asks the socket itself who answers).
    /// </summary>
    public static int? NamedPid(string socketPath)
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var parts = File.ReadAllText(FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2
                   && string.Equals(parts[0].Trim(), socketPath, StringComparison.OrdinalIgnoreCase)
                   && int.TryParse(parts[1].Trim(), out var pid)
                ? pid
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Removes the discovery file (called on the server's clean shutdown). Best-effort.</summary>
    public static void Clear()
    {
        try { File.Delete(FilePath); } catch { /* best effort */ }
    }

    /// <summary>
    /// Stops the recorded local daemon — the local analogue of <c>tmux kill-server</c>. Kills the
    /// recorded live PID and clears the discovery entry. Returns true if a daemon was stopped.
    /// Needed for a full local reset and (on Windows) to release the loaded-DLL locks before
    /// rebuilding the SessionServer.
    /// </summary>
    /// <remarks>
    /// Covers only the CURRENT runtime namespace. A daemon started under a different namespace —
    /// which is how an isolated E2E backend separates itself, by its instance name — is invisible here, and reporting "no running daemon"
    /// while one is very much running reads as "nothing to clean up" at the moment a stale daemon
    /// is about to serve the next request with old code. Use <c>StopAll(allInstances: true)</c>
    /// when that matters; it crosses the instance-isolation boundary, so it is asked for and not
    /// assumed.
    /// </remarks>
    public static bool StopRunning(string reason = "stop requested", Action<string>? log = null)
    {
        var recorded = ReadLive();
        var endpoint = recorded ?? AskSocket(SocketPath);
        if (endpoint is null)
        {
            Clear();
            return false;
        }

        // Clear only once the daemon is gone. Clearing first (as this did) left a daemon that
        // refused the stop — another user's pid, a kill denied — running with no discovery entry,
        // so the next launch started a second daemon beside it instead of finding this one.
        var stopped = Stop(endpoint, recorded is not null ? FilePath : null, reason, log).Stopped;
        if (stopped) Clear();
        return stopped;
    }

    /// <summary>A live local daemon found in some runtime namespace.</summary>
    /// <param name="Namespace">Runtime directory it was discovered in.</param>
    /// <param name="Endpoint">The daemon that SERVES the namespace's socket: the one a connect, a stop or an upgrade reaches.</param>
    /// <param name="InfoPath">The discovery file it was read from (its NAME is derived, not fixed).</param>
    /// <param name="Unreachable">
    /// A live daemon the entry named that does NOT serve the socket (another one answers on it): two daemons for one
    /// instance. Nothing sent to the socket reaches it, so it can be neither upgraded nor asked to stop; it is reported,
    /// never acted on in the serving daemon's name.
    /// </param>
    public sealed record Discovered(string Namespace, Endpoint Endpoint, string InfoPath, Endpoint? Unreachable = null);

    /// <summary>
    /// Finds every live local daemon reachable from this machine's runtime directories.
    /// <para>
    /// The namespace is <c>{TEMP}/beagle-term-{account}{-instance}</c> (or <c>$XDG_RUNTIME_DIR</c>), so another
    /// instance's daemon is in a sibling directory that a namespace-local lookup does not see.
    /// </para>
    /// </summary>
    /// <param name="allInstances">
    /// False (the default) restricts the search to THIS instance's runtime namespace. True
    /// enumerates every sibling namespace on the machine — see <see cref="StopAll"/> for why that
    /// is a deliberate act rather than the default.
    /// </param>
    /// <param name="log">Told about each directory that exists but is not provably this user's own, and so is not read.</param>
    public static IReadOnlyList<Discovered> FindAll(bool allInstances = false, Action<string>? log = null)
    {
        var found = new List<Discovered>();

        foreach (var dir in CandidateRuntimeDirs(allInstances))
        {
            try
            {
                if (!Directory.Exists(dir) && !File.Exists(dir)) continue;
                // Nothing is read from a directory another user could have written in: its discovery file could name
                // any process, and its socket could be anyone's (LocalDaemonProof).
                if (LocalDaemonProof.WhyNotPrivateDirectory(dir) is { } why)
                {
                    log?.Invoke($"not looking in {dir}: {why}");
                    continue;
                }
                Discovered? hit = null;
                foreach (var name in DiscoveryFileNames())
                {
                    var info = Path.Combine(dir, name);
                    if (!File.Exists(info)) continue;
                    if (ReadLiveFrom(info) is { } endpoint)
                    {
                        // The socket is the authority on who serves it. The entry can name a daemon that no longer does:
                        // its socket file was removed under it, a second daemon bound the path, and the two rewrite the
                        // entry over each other. Acting on the entry then sends the request to whoever answers (an
                        // upgrade of the wrong daemon, reported as the right one) and kills the one it named.
                        hit = AskSocket(endpoint.SocketPath) is { } answered && answered.Pid != endpoint.Pid
                            ? new Discovered(dir, answered, info, Unreachable: endpoint)
                            : new Discovered(dir, endpoint, info);
                        break;
                    }
                }
                // No entry names a live daemon here, but one may still serve this namespace's socket: its entry was
                // never written, or was overwritten, or names the donor of a live upgrade. Asked, it says who it is.
                if (hit is null)
                {
                    foreach (var name in DiscoveryFileNames())
                    {
                        var info = Path.Combine(dir, name);
                        if (AskSocket(Path.ChangeExtension(info, ".sock")) is { } answered)
                        {
                            hit = new Discovered(dir, answered, info);
                            break;
                        }
                    }
                }
                if (hit is not null) found.Add(hit);
            }
            catch
            {
                // Unreadable directory — most plausibly another user's on a shared /tmp.
                // Skipping is correct: it is not ours to inspect, let alone stop.
            }
        }

        return found;
    }

    /// <summary>
    /// Stops live local daemons and returns the namespaces actually stopped. By default this is
    /// THIS instance's namespace only.
    /// </summary>
    /// <param name="allInstances">
    /// True crosses the instance boundary and stops every namespace on the machine.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>The default is scoped on purpose.</b> Instance isolation says one instance cannot reach
    /// into another's sessions — that is the whole point of giving a named instance its own socket
    /// namespace and its own database — and "stop every daemon you can find" is precisely such a
    /// reach: an E2E run would kill the developer's working daemon and every terminal in it.
    /// </para>
    /// <para>
    /// The opposite case is real too, which is why the option exists rather than the behaviour
    /// being removed: <c>--stop-local</c> before a rebuild must reap a daemon in a sibling
    /// namespace (another instance's),
    /// because a surviving daemon there goes on serving pre-rebuild code and presents as a code
    /// regression. That caller asks for it explicitly, which is the difference: crossing the
    /// isolation boundary is a decision on the record, not a default nobody chose.
    /// </para>
    /// <para>
    /// Ownership is enforced by the OS rather than re-implemented here: killing a process owned
    /// by another user throws, and that namespace is skipped. On a shared <c>/tmp</c> the sibling
    /// directories may genuinely belong to other people.
    /// </para>
    /// </remarks>
    /// <param name="onlyPids">
    /// When set, only daemons whose recorded pid is in the set are stopped; every other live daemon
    /// is left alone. An installer replacing ONE binary root passes the pids it found running from
    /// that root, so it can look in every namespace (a daemon of that root may live in any) without
    /// stopping an unrelated instance's daemon running other binaries.
    /// </param>
    /// <param name="immediately">
    /// Skip the shutdown warning: the daemon is asked to stop now (<c>server.shutdown {immediately}</c>), the force behaviour
    /// this method always had. Left false, a daemon with terminals running warns every one of them first (a mailbox note,
    /// <c>server.shutdownPending</c>) and waits until none is working or <paramref name="grace"/> has passed; the kill that
    /// follows a daemon that does not go stays the last step.
    /// </param>
    /// <param name="grace">How long agents are given. Null: the daemon's default (30s, <c>BEAGLE_SHUTDOWN_GRACE_SECONDS</c>).</param>
    public static IReadOnlyList<Stopped> StopAll(bool allInstances = false,
        string reason = "stop requested", Action<string>? log = null, IReadOnlySet<int>? onlyPids = null,
        bool immediately = false, TimeSpan? grace = null)
    {
        var stopped = new List<Stopped>();

        foreach (var (ns, endpoint, infoPath, unreachable) in FindAll(allInstances, log))
        {
            if (unreachable is not null && (onlyPids is null || onlyPids.Contains(unreachable.Pid)))
                log?.Invoke($"pid {unreachable.Pid} is a session daemon of {ns} that no longer serves its socket " +
                    $"(pid {endpoint.Pid} does): nothing sent to the socket reaches it, so it is not stopped from here");
            if (onlyPids is not null && !onlyPids.Contains(endpoint.Pid)) continue;

            var (didStop, graceful) = Stop(endpoint, File.Exists(infoPath) ? infoPath : null, reason, log, immediately, grace);
            if (!didStop) continue;

            stopped.Add(new Stopped(ns, endpoint.Pid, graceful));
            try { File.Delete(infoPath); }
            catch { /* best effort — the daemon is dead either way */ }
        }

        return stopped;
    }

    /// <summary>A daemon this process stopped.</summary>
    /// <param name="Graceful">
    /// True when it answered <c>server.shutdown</c> and exited on its own. False means it was
    /// killed, so its state is whatever the last save left — worth saying out loud rather than
    /// reporting every stop as if it were clean.
    /// </param>
    public sealed record Stopped(string Namespace, int Pid, bool Graceful);

    /// <summary>
    /// Runtime directories that may hold a daemon. Scoped to this process's own directory unless
    /// <paramref name="allInstances"/>, in which case the directories of every instance this user has run are included.
    /// </summary>
    /// <remarks>
    /// Every directory here is COMPUTED by <see cref="SocketPathBuilder.CandidateDirectories(SocketPathBuilder.SocketInputs)"/>
    /// for a known instance name; none is found by listing a shared place. This used to glob <c>beagle-term-*</c> and
    /// <c>bt-*</c> in the temp directory, which on a shared <c>/tmp</c> is every other user's folder too, and whatever a
    /// discovery file there named was stopped. The instances a user has run are the ones with a data directory
    /// (<see cref="BeagleTermPaths.InstanceDirectory"/>): every daemon creates its own, under the user's private data root.
    /// </remarks>
    private static IEnumerable<string> CandidateRuntimeDirs(bool allInstances)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var settings = PathSettings.Current;
        var current = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(current) && seen.Add(current))
            yield return current;
        // Where an earlier daemon of THIS instance may have bound when its path was built under
        // other conditions (a shorter TEMP then, the short-folder fallback now, or the reverse).
        foreach (var dir in SocketPathBuilder.CandidateDirectories(settings))
            if (seen.Add(dir))
                yield return dir;
        var inputs = SocketPathBuilder.CurrentInputs(settings);
        foreach (var dir in SocketPathBuilder.LegacyUidDirectories(inputs))
            if (seen.Add(dir))
                yield return dir;

        if (!allInstances) yield break;

        foreach (var instance in KnownInstances(settings))
            foreach (var dir in SocketPathBuilder.CandidateDirectories(inputs with { Instance = instance })
                         .Concat(SocketPathBuilder.LegacyUidDirectories(inputs with { Instance = instance })))
                if (seen.Add(dir))
                    yield return dir;
    }

    /// <summary>
    /// The instances this user has run: the default one, this process's, and each named one with a data directory
    /// (<c>&lt;data root&gt;/instances/&lt;name&gt;</c>, in the user's own data root, never a shared directory).
    /// </summary>
    internal static IEnumerable<string> KnownInstances(PathSettings settings)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal)
        {
            BeagleTermPaths.DefaultInstance,
            BeagleTermPaths.InstanceName,
        };
        var instancesRoot = Path.Combine(BeagleTermPaths.DataDirectoryFor(BeagleTermPaths.DefaultInstance, settings), "instances");
        try
        {
            if (Directory.Exists(instancesRoot))
                foreach (var dir in Directory.EnumerateDirectories(instancesRoot))
                    names.Add(BeagleTermPaths.Normalize(Path.GetFileName(dir)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The user's own data root unreadable: only the instances named above.
        }
        return names;
    }

    /// <summary>How long a daemon is given to exit on its own after it acknowledges the stop.</summary>
    public static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(5);

    /// <summary>Budget for the shutdown RPC itself (connect, write, read the ack).</summary>
    private static readonly TimeSpan ShutdownRpcTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Stops the recorded daemon: <c>server.shutdown</c> first, a hard kill only if it has not
    /// gone within <see cref="GracePeriod"/>. Returns whether it was stopped and whether the
    /// graceful path did it.
    ///
    /// <para>
    /// <b>Why the RPC comes first.</b> This used to be <c>Process.Kill(entireProcessTree)</c> and
    /// nothing else. The daemon's <c>SaveState</c> runs on SIGTERM/SIGINT and on its own dispose —
    /// paths a kill goes nowhere near — and on Windows, where the local daemon mostly runs, there
    /// is no SIGTERM to send in the first place. So every <c>--stop-local</c> destroyed the
    /// session registry of whatever it hit, and any GUI still attached learned about it only as a
    /// dead socket. The RPC saves state, tells the attached clients which instance is going, and
    /// exits through the normal teardown.
    /// </para>
    /// <para>
    /// The kill is kept as the fallback because a wedged daemon is exactly what someone reaching
    /// for <c>--stop-local</c> often has: a graceful stop that can hang is not a stop.
    /// </para>
    /// </summary>
    /// <returns>
    /// (false, _) when the daemon is already gone, is not ours to stop, or when the PID now
    /// belongs to a DIFFERENT process than the one recorded — killing that tree is exactly the
    /// accident the start-time check exists to prevent, and it is checked here as well as in
    /// <see cref="ReadLiveFrom"/> because the two reads are seconds apart.
    /// </returns>
    private static (bool Stopped, bool Graceful) Stop(Endpoint endpoint, string? infoPath, string reason,
        Action<string>? log, bool immediately = false, TimeSpan? grace = null)
    {
        // Nothing is sent in a daemon's name, and nothing is killed, until it is proven to be this user's own: a record
        // in a directory someone else could write names whatever they like (LocalDaemonProof).
        if (LocalDaemonProof.WhyNotOurs(endpoint, infoPath) is { } why)
        {
            log?.Invoke($"not stopping pid {endpoint.Pid}: {why}");
            return (false, false);
        }

        Process p;
        try { p = Process.GetProcessById(endpoint.Pid); }
        catch { return (false, false); }

        using (p)
        {
            try
            {
                if (!IsRecordedProcess(p, endpoint.StartTimeUtcTicks)) return (false, false);
                if (p.HasExited) return (true, true);

                var ack = RequestShutdown(endpoint.SocketPath, reason, immediately, grace);
                if (ack.Stopping)
                {
                    // A daemon that warned its terminals first is waiting for them: the wait is the agents' grace
                    // (the daemon's own deadline) and THEN the usual grace to exit.
                    var wait = GracePeriod + ack.Remaining;
                    if (ack.Pending)
                        log?.Invoke($"the session server (pid {endpoint.Pid}) warned its terminals ({ack.Working} still working) and " +
                            $"stops when they are idle or in at most {Math.Ceiling(ack.Remaining.TotalSeconds):0}s");
                    if (p.WaitForExit((int)Math.Min(wait.TotalMilliseconds, int.MaxValue - 1)))
                        return (true, true);
                }

                if (p.HasExited) return (true, true);

                // Prove the identity AGAIN, immediately before the kill.
                //
                // Up to ~7s has passed since the check above (2s RPC budget + 5s grace), and the
                // daemon may have exited inside it — which is precisely when its PID becomes
                // available for reuse. On Unix `Process.Kill` is a signal to a NUMBER: there is no
                // handle keeping the identity pinned the way there is on Windows, so a recycled
                // PID means SIGKILL to an unrelated process TREE. `HasExited` alone cannot see
                // that; it reports the pid as live, because it is — just not as us.
                //
                // Refresh first: StartTime is cached from the earlier read, and a cached value
                // would agree with itself no matter which process now holds the pid.
                p.Refresh();
                if (p.HasExited) return (true, true);

                if (!IsRecordedProcess(p, endpoint.StartTimeUtcTicks))
                {
                    // The daemon is gone (that is why its pid was reusable), but we did not stop
                    // it and must not claim to. Said out loud rather than skipped in silence: a
                    // caller that sees nothing reported here would otherwise conclude the daemon
                    // is still running.
                    log?.Invoke($"pid {endpoint.Pid} is no longer the recorded daemon " +
                        "(its start time changed — the pid was reused); not killing it");
                    return (false, false);
                }

                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
                return (true, false);
            }
            catch
            {
                return (false, false);
            }
        }
    }

    /// <summary>
    /// Asks the daemon on <paramref name="socketPath"/> to shut itself down. True only when it
    /// acknowledged with <c>stopping: true</c> — a daemon that cannot end its own run loop
    /// answers <c>stopping: false</c>, and treating that as success would leave it running while
    /// the caller reported it stopped.
    /// </summary>
    private static ShutdownAck RequestShutdown(string socketPath, string reason, bool immediately, TimeSpan? grace)
    {
        try
        {
            // Off the current context: this is called from synchronous CLI code, and a captured
            // context is how a sync-over-async wait deadlocks.
            return Task.Run(() => RequestShutdownAsync(socketPath, reason, immediately, grace)).GetAwaiter().GetResult();
        }
        catch
        {
            // No socket, nothing listening, a daemon too old to know the method — all mean the
            // same thing to the caller: fall back to the kill.
            return ShutdownAck.None;
        }
    }

    /// <summary>The daemon's answer to <c>server.shutdown</c>: whether it will end itself, and whether it first waits on its terminals.</summary>
    internal readonly record struct ShutdownAck(bool Stopping, bool Pending, TimeSpan Remaining, int Working)
    {
        public static readonly ShutdownAck None = new(false, false, TimeSpan.Zero, 0);
    }

    /// <param name="budget">Test seam: instead of <see cref="ShutdownRpcTimeout"/>, for a test that is not about the budget.</param>
    internal static async Task<ShutdownAck> RequestShutdownAsync(string socketPath, string reason, bool immediately, TimeSpan? grace, TimeSpan? budget = null)
    {
        using var cts = new CancellationTokenSource(budget ?? ShutdownRpcTimeout);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);

        await using var stream = new NetworkStream(socket, ownsSocket: false);
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true };

        // Hand-built rather than routed through a bridge: this is one request on a socket that is
        // about to close, and pulling the whole client stack into a stop command would make the
        // stop depend on everything it is stopping. Local daemons auto-authenticate, which is
        // what makes a bare request legal here.
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "server.shutdown",
            // `immediately` and `graceSeconds` are read by a daemon that warns its terminals; an older one ignores both.
            @params = new { reason, immediately, graceSeconds = grace?.TotalSeconds },
        });
        await writer.WriteLineAsync(request.AsMemory(), cts.Token);

        // The reply is the line that carries our id. A daemon with terminals starts a shutdown plan before it answers,
        // and the plan's server.shutdownPending / server.shutdownProceeding notices go to every client, this one
        // included, and can be written first. Reading the first line as the reply took a notice for "no answer", and
        // the stop fell straight through to the kill: the daemon died mid-shutdown (state unsaved), and on Windows its
        // terminals were left running in the PTY host until another daemon swept them.
        using var doc = await ReadReplyAsync(reader, cts.Token);
        if (doc is null) return ShutdownAck.None;
        if (!doc.RootElement.TryGetProperty("result", out var result)
            || !result.TryGetProperty("stopping", out var stopping)
            || stopping.ValueKind != JsonValueKind.True)
            return ShutdownAck.None;
        var pending = result.TryGetProperty("pending", out var p) && p.ValueKind == JsonValueKind.True;
        var remainingMs = pending && result.TryGetProperty("remainingMs", out var r) && r.TryGetInt64(out var ms) ? ms : 0;
        var working = result.TryGetProperty("working", out var w) && w.TryGetInt32(out var n) ? n : 0;
        return new ShutdownAck(true, pending, TimeSpan.FromMilliseconds(Math.Max(0, remainingMs)), working);
    }

    /// <summary>The response to request id 1, skipping the notifications written before it; null if the stream ends first.</summary>
    private static async Task<JsonDocument?> ReadReplyAsync(StreamReader reader, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && id.TryGetInt32(out var n) && n == 1)
                return doc;
            doc.Dispose();
        }
        return null;
    }

    /// <summary>
    /// Reads the discovery file and returns the endpoint IF the recorded process is still alive
    /// and, where the file records one, still has the recorded start time. Returns null when the
    /// file is missing/malformed or the daemon is dead (stale entry). A subsequent connect + health
    /// probe is still the authoritative check.
    /// </summary>
    public static Endpoint? ReadLive() => ReadLiveFrom(FilePath) ?? ReadLiveOfAnEarlierBuild();

    /// <summary>
    /// A live daemon of a build that named the directory after an exported <c>UID</c>
    /// (<see cref="SocketPathBuilder.LegacyUidDirectories(SocketPathBuilder.SocketInputs)"/>). Missed, a second daemon
    /// starts beside it on the same database while the terminals stay in the first. It goes on being used until it ends;
    /// the next one binds in this build's directory.
    /// </summary>
    private static Endpoint? ReadLiveOfAnEarlierBuild()
    {
        foreach (var dir in SocketPathBuilder.LegacyUidDirectories(SocketPathBuilder.CurrentInputs(PathSettings.Current)))
        {
            if (!Directory.Exists(dir) || LocalDaemonProof.WhyNotPrivateDirectory(dir) is not null) continue;
            foreach (var name in DiscoveryFileNames())
                if (ReadLiveFrom(Path.Combine(dir, name)) is { } endpoint) return endpoint;
        }
        return null;
    }

    /// <summary>
    /// <see cref="ReadLive"/>, else whoever answers on this instance's well-known socket (<see cref="AskSocket"/>).
    /// </summary>
    public static Endpoint? ReadLiveOrAsk() => ReadLive() ?? AskSocket(SocketPath);

    /// <summary>How long asking a socket who serves it may take: the connect and the <c>health</c> answer.</summary>
    private static readonly TimeSpan AskBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The daemon serving <paramref name="socketPath"/>, by its own answer: <c>health</c> (which a local daemon answers
    /// before any auth) carries its pid, whose start time is read here. Null when nothing listens, nothing answers within
    /// <see cref="AskBudget"/>, or the answer names no live process.
    /// </summary>
    /// <remarks>
    /// The discovery file is the daemon's own best-effort note of itself, and the socket is the authority on who serves
    /// it. After a live upgrade on a Windows tablet (2026-12-09) the entry did not name the successor, and every reader
    /// took "no entry" for "no daemon": the window started a daemon every ~13s against the live one (each refused the
    /// bind), and the next install's <c>--stop-local --live-first</c> printed "No running local session daemon" and
    /// killed the daemon it had kept running to upgrade.
    /// </remarks>
    public static Endpoint? AskSocket(string socketPath)
    {
        if (!File.Exists(socketPath)) return null;
        try
        {
            // Off the current context: called from synchronous CLI code (see RequestShutdown).
            return Task.Run(() => AskSocketAsync(socketPath, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc cref="AskSocket"/>
    /// <exception cref="OperationCanceledException">Only when <paramref name="ct"/> is cancelled.</exception>
    public static async Task<Endpoint?> AskSocketAsync(string socketPath, CancellationToken ct)
    {
        if (!File.Exists(socketPath)) return null;
        // An answer from a socket in a directory others could have made names whatever they like.
        if (LocalDaemonProof.WhyNotSafeToConnect(socketPath) is not null) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(AskBudget);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "health" }).AsMemory(), cts.Token)
                .ConfigureAwait(false);
            using var doc = await ReadReplyAsync(reader, cts.Token).ConfigureAwait(false);
            if (doc is null
                || !doc.RootElement.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("pid", out var p)
                || !p.TryGetInt32(out var pid)
                || pid <= 0)
                return null;
            var startTicks = ProcessStartTicks(pid);
            return IsProcessAlive(pid, startTicks) ? new Endpoint(socketPath, pid, startTicks) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Whether the process <paramref name="endpoint"/> names still runs (same pid, same start time).</summary>
    public static bool IsAlive(Endpoint endpoint) => IsProcessAlive(endpoint.Pid, endpoint.StartTimeUtcTicks);

    /// <summary>Whether anything accepts a connection on <paramref name="socketPath"/> (within a second).</summary>
    public static bool IsServed(string socketPath) => IsListening(socketPath);

    /// <summary>Same as <see cref="ReadLive"/> for a discovery file in any runtime namespace.</summary>
    private static Endpoint? ReadLiveFrom(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;

            var parts = File.ReadAllText(filePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            var socketPath = parts[0].Trim();
            if (socketPath.Length == 0) return null;
            if (!int.TryParse(parts[1].Trim(), out var pid)) return null;

            // Optional third line. A malformed one is treated as absent rather than as a mismatch:
            // the older, PID-only behaviour is the conservative fallback.
            long? startTicks = parts.Length >= 3 && long.TryParse(parts[2].Trim(), out var t) ? t : null;

            if (!IsProcessAlive(pid, startTicks)) return null;

            return new Endpoint(socketPath, pid, startTicks);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The start time of a process as UTC ticks, or null when it cannot be read (no such process,
    /// or one we lack permission to inspect).
    /// </summary>
    public static long? ProcessStartTicks(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the recorded daemon still runs. <see cref="Process.GetProcessById(int)"/> enumerates live processes
    /// and needs no access to the process; <see cref="Process.HasExited"/> opens it, and an ELEVATED daemon's DACL
    /// refuses a non-elevated caller ("Access is denied", a <see cref="System.ComponentModel.Win32Exception"/>).
    /// That used to fall into the catch-all and read as "no such process": a window met a live, elevated daemon in
    /// session 0, found "nobody" in discovery, lost the bind race to it every ~13s, and never said why. A process
    /// that exists but cannot be opened is ALIVE with its identity unprovable — the same answer
    /// <see cref="IsRecordedProcess"/> gives when the start time cannot be read — and the caller decides whether it
    /// may use it (LocalDaemonHolderPolicy in the GUI).
    /// </summary>
    internal static bool IsProcessAlive(int pid, long? recordedStartTicks)
    {
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch { return false; } // no such process

        using (p)
        {
            try
            {
                return !p.HasExited && IsRecordedProcess(p, recordedStartTicks);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return true; // exists, and refuses to be opened by us: alive, identity unprovable
            }
            catch
            {
                return false; // exited between the lookup and the check
            }
        }
    }

    /// <summary>
    /// Asks whatever listens on <paramref name="socketPath"/> to shut down (<c>server.shutdown</c>, immediately), and
    /// waits up to <paramref name="wait"/> for the socket to stop accepting. True when it went. For a holder this
    /// process cannot kill — an elevated daemon refuses a non-elevated <c>TerminateProcess</c> — the socket is the one
    /// way to reach it, and a local daemon auto-authenticates a same-user connect.
    /// </summary>
    public static bool RequestShutdownAt(string socketPath, string reason, TimeSpan wait)
    {
        if (!RequestShutdown(socketPath, reason, immediately: true, grace: null).Stopping) return false;
        var deadline = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsListening(socketPath)) return true;
            Thread.Sleep(200);
        }
        return !IsListening(socketPath);
    }

    private static bool IsListening(string socketPath)
    {
        if (!File.Exists(socketPath)) return false;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="p"/> is the process the file described. Without a recorded start
    /// time there is nothing to compare, so the PID is taken at its word (pre-field files). If the
    /// start time cannot be read — access denied on a process that is not ours — the mismatch
    /// cannot be proven either, and a live PID is again taken at its word.
    ///
    /// <para>
    /// Call it on a FRESHLY read process. <see cref="Process.StartTime"/> is cached after its
    /// first read, so re-checking the same object without <see cref="Process.Refresh"/> compares
    /// a value with itself and can never detect the pid reuse it exists to detect.
    /// </para>
    /// </summary>
    internal static bool IsRecordedProcess(Process p, long? recordedStartTicks)
    {
        if (recordedStartTicks is not { } recorded) return true;

        long actual;
        try { actual = p.StartTime.ToUniversalTime().Ticks; }
        catch { return true; }

        return Math.Abs(actual - recorded) <= StartTimeTolerance.Ticks;
    }
}
