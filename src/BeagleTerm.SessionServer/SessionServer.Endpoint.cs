using System.Net.Sockets;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>What <see cref="SessionServer.CheckEndpointAsync"/> found.</summary>
internal enum EndpointCheck
{
    /// <summary>This server does not serve a socket (not bound, handed over, stopping, mid-upgrade, displaced).</summary>
    NotServing,
    /// <summary>The socket file is there and, when asked, this server answered on it.</summary>
    Intact,
    /// <summary>The socket file had gone; this server bound it again.</summary>
    Restored,
    /// <summary>Another server answers on this server's path: this one is unreachable and has stopped claiming it.</summary>
    Displaced,
    /// <summary>Could not tell or could not restore this time (another server between its probe and its bind); asked again later.</summary>
    Undecided,
}

/// <summary>
/// A server's socket file can go while the server runs. On a Windows tablet (2026-12-17) the whole runtime directory
/// (<c>%TEMP%\beagle-term-&lt;user&gt;</c>) was removed under a running daemon: its listener stayed open on a path that no
/// longer existed, so no new client could reach it, and the next window found "no socket", started a second daemon
/// beside it, and that one bound the path. The first kept its terminals (a Claude session among them) and went on
/// polling the fleet; the two rewrote the discovery entry over each other every few seconds; and the next install's
/// live upgrade, reading the entry, named the first daemon but reached the second through the socket, upgraded THAT one
/// (moved=0), and reported the first as "left running" for good.
/// <para>
/// So a server looks after its own endpoint (<see cref="CheckEndpointAsync"/>, every few seconds from <c>Program</c>):
/// a socket file that has gone is bound again, which keeps the server the one every client reaches and makes a second
/// one unnecessary; and a path another server answers on is no longer this server's to claim. A displaced server stops
/// publishing the discovery entry, never deletes the other's socket, pid or key file on its way out, and ends at once
/// when it runs no terminal. One that does run terminals keeps them (ending them is what an upgrade exists to prevent)
/// and says so loudly; on a PTY-host platform the server that serves the path takes them over once it goes
/// (<c>CrashRecovery</c>, held-elsewhere watch).
/// </para>
/// </summary>
public sealed partial class SessionServer
{
    private readonly SemaphoreSlim _endpointGate = new(1, 1);
    private volatile bool _displaced;
    private volatile bool _endedDisplaced;
    /// <summary>The path was given up for a successor that failed, and could not be bound again yet.</summary>
    private volatile bool _endpointLost;

    /// <summary>How long this server waits for another that is between its probe and its bind.</summary>
    internal TimeSpan BindLockWait { get; set; } = LocalSocketGuard.BindLockTimeout;

    /// <summary>Set by <c>Program</c> for a live upgrade's successor: the path it binds was just released to it.</summary>
    internal bool AdoptsFromDonor { get; set; }

    /// <summary>Another server serves this server's socket path; this one is unreachable to new clients.</summary>
    public bool Displaced => _displaced;

    /// <summary>
    /// Looks after this server's socket: binds it again when the file has gone, and, when <paramref name="verify"/>,
    /// asks the path who answers on it. Never throws. Cheap when the file is there and nothing is to be verified.
    /// </summary>
    internal async Task<EndpointCheck> CheckEndpointAsync(bool verify, CancellationToken ct = default)
    {
        if (_displaced) return await EndDisplacedAsync().ConfigureAwait(false);
        if (!ServesEndpoint) return EndpointCheck.NotServing;
        var exists = File.Exists(_socketPath);
        if (exists && !verify && !_endpointLost) return EndpointCheck.Intact;
        try
        {
            if (!await _endpointGate.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false)) return EndpointCheck.Undecided;
        }
        catch (OperationCanceledException) { return EndpointCheck.Undecided; }
        try
        {
            if (!ServesEndpoint) return EndpointCheck.NotServing;
            if (_endpointLost)
            {
                if (!await ReclaimEndpointAsync().ConfigureAwait(false))
                {
                    // Refused is also what a server that is only starting causes. The path is another's once somebody answers there.
                    try { if (await AskPathAsync(ct).ConfigureAwait(false) is null) return EndpointCheck.Undecided; }
                    catch (SocketException) { return EndpointCheck.Undecided; }
                    return await BecomeDisplacedAsync().ConfigureAwait(false);
                }
                return _endpointLost ? EndpointCheck.Undecided : EndpointCheck.Restored;
            }
            if (File.Exists(_socketPath))
            {
                return await AnswersHereAsync(ct).ConfigureAwait(false) switch
                {
                    true => EndpointCheck.Intact,
                    false => await BecomeDisplacedAsync().ConfigureAwait(false),
                    null => EndpointCheck.Undecided,
                };
            }
            return await RestoreEndpointAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"endpoint: check failed ({ex.GetType().Name}: {ex.Message})");
            return EndpointCheck.Undecided;
        }
        finally { _endpointGate.Release(); }
    }

    /// <summary>
    /// Whether another process claims this server's path: the discovery entry (local mode) or the pid file (remote mode)
    /// names a pid that is not this one. Two servers on one path rewrite that claim over each other, so this is the cheap
    /// sign that the path should be asked who answers on it — asking on every check would be a connection every few
    /// seconds, which also resets the idle clocks.
    /// </summary>
    internal bool SomeoneElseClaimsEndpoint()
    {
        int? named;
        if (_localMode) named = BeagleTerm.Utilities.LocalServerDiscovery.NamedPid(_socketPath);
        else
        {
            try { named = File.Exists(_pidPath) && int.TryParse(File.ReadAllText(_pidPath).Trim(), out var p) ? p : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { named = null; }
        }
        return named is { } pid && pid != Environment.ProcessId;
    }

    /// <summary>Not once it is ending: bound again then, the path would be taken when the next server starts, and free soon after.</summary>
    private bool ServesEndpoint =>
        (_boundSocket || _endpointLost) && !_displaced && !HandedOver && Volatile.Read(ref _upgrading) == 0 && !IsEnding;

    /// <summary>
    /// Whether a connection to this server's path reaches THIS server: <c>health</c> names the client id it was given,
    /// and only this server's own client table has it (in-process test servers share a pid and an instance id). Null when
    /// nothing answered in time: a busy machine is not proof of anything.
    /// </summary>
    internal async Task<bool?> AnswersHereAsync(CancellationToken ct)
    {
        try
        {
            bool? ours = null;
            // Looked up while the connection is open: this server forgets the client as soon as it closes.
            await AskPathAsync(ct, whileConnected: health =>
            {
                if (health.TryGetProperty("clientId", out var id) && id.GetString() is { Length: > 0 } clientId) ours = _clients.ContainsKey(clientId);
            }).ConfigureAwait(false);
            return ours;
        }
        catch (SocketException)
        {
            // The file is there and nothing accepts on it: not ours (ours accepts). A stale file from another server that
            // ended — taken back on the next check only if it is gone by then; never deleted from here.
            return false;
        }
    }

    /// <summary>
    /// What the server at this server's path answers to <c>health</c>, or null when nothing answered in time. The connection is
    /// closed when this returns; <paramref name="whileConnected"/> sees the answer before that.
    /// </summary>
    /// <exception cref="SocketException">Nothing accepts there.</exception>
    private async Task<JsonElement?> AskPathAsync(CancellationToken ct, TimeSpan? within = null, Action<JsonElement>? whileConnected = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(within ?? TimeSpan.FromSeconds(5));
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), cts.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true };
            await writer.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"health"}""".AsMemory(), cts.Token).ConfigureAwait(false);
            while (await reader.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Length > 1 << 20) return null;
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("id", out _)) continue; // a notification
                if (!doc.RootElement.TryGetProperty("result", out var result)) return null;
                whileConnected?.Invoke(result);
                return result.Clone();
            }
            return null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The socket file has gone: bind the path again, under the same lock a starting server takes.</summary>
    private async Task<EndpointCheck> RestoreEndpointAsync(CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_socketPath)!;
        BeagleTerm.Utilities.PrivateDirectory.EnsureSocketDirectory(dir);
        IDisposable? bindLock;
        try { bindLock = await LocalSocketGuard.LockForBindAsync(_socketPath, BindLockWait, ct).ConfigureAwait(false); }
        catch (SocketInUseException) { return EndpointCheck.Undecided; } // a server is starting on the path: look again next time
        using (bindLock)
        {
            if (IsEnding) return EndpointCheck.NotServing; // told to stop while it waited for the lock
            // Another server bound it between the look and the lock: the path is its now.
            if (File.Exists(_socketPath))
                return await AnswersHereAsync(ct).ConfigureAwait(false) == false ? await BecomeDisplacedAsync().ConfigureAwait(false) : EndpointCheck.Undecided;

            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
                listener.Listen(LocalSocketGuard.Backlog);
            }
            catch
            {
                listener.Dispose();
                throw;
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // The old listener is open on a path that no longer exists: nobody can reach it. Its accept loop ends with it;
            // the clients it accepted are served on as before (the server lifetime, not the listener's).
            var old = _listener;
            _listenCts?.Cancel();
            AbandonListener(old);
            if (_acceptTask is { } accept)
            {
                try { await accept.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); } catch { }
            }
            _listener = listener;
            StartAccepting();
            if (!_localMode)
            {
                if (!File.Exists(_pidPath)) WritePidFile();
                if (!File.Exists(_authKeyPath)) WriteAuthKeyFile();
            }
        }
        ServerLog.Log($"endpoint: the socket {_socketPath} had gone (its directory cleaned?); bound it again — this server stays the one clients reach");
        if (_pqListener is { } pq && !File.Exists(pq.Endpoint) && !pq.Endpoint.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // The program question endpoint lived in the same directory: opened again beside the socket.
            try { await pq.DisposeAsync().ConfigureAwait(false); } catch { }
            _pqListener = null;
            await StartProgramQuestionAsync(ct).ConfigureAwait(false);
        }
        return EndpointCheck.Restored;
    }

    /// <summary>
    /// Another server answers on this server's path. This one can no longer be reached by a new client, so it stops
    /// claiming the path (the discovery entry, and the files it would delete on its way out are the other server's now),
    /// and ends at once when it runs nothing. With terminals or other work it stays and says so: ending them is never this call's.
    /// </summary>
    private async Task<EndpointCheck> BecomeDisplacedAsync()
    {
        _displaced = true;
        _endpointLost = false;
        GiveUpFiles();
        // Whatever is at the path now is the other server's: this one's exit must not delete it.
        _boundSocket = false;
        _listenCts?.Cancel();
        AbandonListener(_listener);
        _listener = null;

        var works = HasWork();
        ServerLog.Log($"endpoint: DISPLACED — another session server (pid {OtherPid()?.ToString() ?? "unknown"}) answers on {_socketPath}; " +
            $"this one (pid {Environment.ProcessId}) is unreachable to new clients and stops claiming the path. " +
            (works
                ? "It keeps the terminals and other work it runs; stop this process to hand them to the server that serves the path" +
                  (PtyHost.PtyHostRouting.TakesTerminals ? " (they stay in the PTY host and that server takes them over)." : ".")
                : "It runs nothing, so it stops now."));
        if (!works) await EndDisplacedAsync().ConfigureAwait(false);
        return EndpointCheck.Displaced;
    }

    /// <summary>
    /// The server at the path reads and writes the files both have read, the backlog's first; from here only what becomes of this
    /// one's own work still reaches it.
    /// </summary>
    private void GiveUpFiles()
    {
        _backlogHandler.Sources?.GiveUp();
        _backlogHandler.Service.GiveUp();
        _ = _proofHandler.Drafts?.HoldAsync(TimeSpan.FromSeconds(5));
        foreach (var participant in HandoverParticipants())
        {
            try { participant.OnPathTaken(); }
            catch (Exception ex) { ServerLog.Log($"endpoint: {participant.GetType().Name} did not give up its files: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Whether a stop would end something here: a terminal of either kind, a PowerShell command still running, an agent chat.
    /// Work that cannot be read counts as there. So does what idle self-shutdown keeps (<see cref="HasLiveDetachedWork"/>, a user's
    /// idle shell among it), while a client is connected that can still use it: no new one can get here.
    /// </summary>
    private bool HasWork() =>
        _shutdown.HasTerminals() || _sessionHandler.HandoverCandidates().Count > 0 || _shutdown.HasOtherWork()
        || (!_clients.IsEmpty && HasLiveDetachedWork(out _));

    /// <summary>A displaced server stays for its work only: once the last of it has ended, it ends too.</summary>
    private async Task<EndpointCheck> EndDisplacedAsync()
    {
        if (_endedDisplaced || HandedOver || Volatile.Read(ref _upgrading) != 0 || Volatile.Read(ref _disposed) != 0) return EndpointCheck.NotServing;
        if (HasWork()) return EndpointCheck.Displaced;
        _endedDisplaced = true;
        await FinalStopAsync("displaced").ConfigureAwait(false);
        return EndpointCheck.Displaced;
    }

    /// <summary>
    /// Listeners closed while the path they were bound to belongs to someone else, kept referenced so they are never
    /// disposed: .NET's <see cref="Socket.Dispose()"/> deletes the file of a bound <see cref="UnixDomainSocketEndPoint"/>,
    /// which by then is the NEW socket at that path (this server's restored one, or the server that displaced it).
    /// One per restore or displacement: a handful in a daemon's life.
    /// </summary>
    private static readonly List<Socket> s_abandonedListeners = [];

    /// <summary>Stops <paramref name="listener"/> accepting without deleting whatever is at its path now.</summary>
    internal static void AbandonListener(Socket? listener)
    {
        if (listener is null) return;
        lock (s_abandonedListeners) s_abandonedListeners.Add(listener);
        try { listener.SafeHandle.Dispose(); } catch { }
    }

    /// <summary>Who is at the path when a hand-over did not end with the successor's word.</summary>
    private enum SuccessorAnswer
    {
        /// <summary>The successor, with this server's terminals.</summary>
        Serves,
        /// <summary>A server that does not follow this one.</summary>
        IsAnother,
        /// <summary>Somebody holds the path and says nothing, and it is not the successor: a server that is starting, which may fail.</summary>
        Silent,
        NobodyThere,
        /// <summary>The successor never said, and its process was ended: the path can be tried again.</summary>
        Ended,
    }

    /// <summary>How long a donor asks the server at its path whether it is the successor, before it ends the successor.</summary>
    internal TimeSpan SuccessorAnswerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether the successor's process still runs. Tests, whose servers share one process, say so themselves.</summary>
    internal Func<int, bool> AdopterLives { get; set; } = pid => pid <= 0 || BeagleTerm.Utilities.LocalServerDiscovery.IsProcessAlive(pid, null);

    /// <summary>
    /// Ends the successor's process and waits a few seconds until it has gone; false when it cannot be ended. Once it is killed it
    /// runs nothing any more, however long it takes to go. It ends no terminal: this server
    /// still holds its own copy of every one. Tests, whose servers share one process, say what happens themselves.
    /// </summary>
    internal Func<int, long?, bool> EndAdopter { get; set; } = (pid, started) =>
    {
        // By start time too: a pid used again by another program is never ended.
        if (pid <= 0 || pid == Environment.ProcessId || started is null) return false;
        try
        {
            if (!BeagleTerm.Utilities.LocalServerDiscovery.IsProcessAlive(pid, started)) return true;
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            process.Kill();
            if (!process.WaitForExit(5000)) ServerLog.Log($"live-upgrade: the successor (pid {pid}) was killed and has not gone yet");
            return true;
        }
        catch (ArgumentException) { return true; } // gone meanwhile
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ServerLog.Log($"live-upgrade: the successor (pid {pid}) could not be ended: {ex.GetType().Name}");
            return false;
        }
    };

    /// <summary>
    /// After a hand-over that did not end with the successor's word: whether the server at the path has this one's terminals. Held
    /// is not proof of it. The path is free while the successor starts, and any window that connects then starts a server of its
    /// own there; letting go for that one ended every terminal. The successor names this server as the one before it as soon as it
    /// adopts.
    /// <para>
    /// A server that is starting holds the path long before it answers. One that says nothing is the successor only if the
    /// successor still runs and has not given up (<paramref name="gaveUp"/>): it gives up at once when it finds the path taken. So a
    /// silent path is never taken for it on the strength of time alone.
    /// </para>
    /// <para>
    /// A successor that has not said by <see cref="SuccessorAnswerTimeout"/> that it follows this server is ended: it could still
    /// take the terminals over after this server went on with them, and letting go for it would be a guess. Only one that cannot be
    /// ended and never answered at all is taken for the one that serves.
    /// </para>
    /// </summary>
    private async Task<SuccessorAnswer> SuccessorServesAsync(int adopterPid, long? adopterStarted, bool gaveUp, CancellationToken ct)
    {
        var until = System.Diagnostics.Stopwatch.StartNew();
        var answered = false;
        while (true)
        {
            // Read before the question: a successor that ends after it answered is told by its answer.
            var mayServe = !gaveUp && AdopterLives(adopterPid);
            try
            {
                if (await AskPathAsync(ct, mayServe ? TimeSpan.FromTicks(Math.Min(SuccessorAnswerTimeout.Ticks, TimeSpan.TicksPerSecond * 5)) : TimeSpan.FromMilliseconds(500)).ConfigureAwait(false) is { } health)
                {
                    if (health.TryGetProperty("predecessorInstanceIds", out var before) && before.ValueKind == JsonValueKind.Array
                        && before.EnumerateArray().Any(id => id.GetString() == InstanceId)) return SuccessorAnswer.Serves;
                    // Bound, and it has not adopted yet: it is about to, or gives the path up again.
                    var starting = adopterPid > 0 && health.TryGetProperty("pid", out var pid) && pid.GetInt32() == adopterPid;
                    if (!starting) return SuccessorAnswer.IsAnother;
                    answered = true;
                }
            }
            catch (SocketException) { return SuccessorAnswer.NobodyThere; }
            if (!mayServe) return SuccessorAnswer.Silent;
            if (until.Elapsed > SuccessorAnswerTimeout)
            {
                ServerLog.Log($"live-upgrade: the successor (pid {adopterPid}) did not say it serves; ending it");
                if (EndAdopter(adopterPid, adopterStarted)) return SuccessorAnswer.Ended;
                return answered ? SuccessorAnswer.IsAnother : SuccessorAnswer.Serves;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Another server took the path while this one's successor was starting: as <see cref="BecomeDisplacedAsync"/>, except that
    /// this server does not end here, where a hand-over is still being undone (<see cref="EndDisplacedAsync"/> does it later).
    /// It asks that server nothing: the terminals are paused until this returns.
    /// </summary>
    private void PathTakenDuringHandover()
    {
        _displaced = true;
        _endpointLost = false;
        GiveUpFiles();
        ServerLog.Log($"live-upgrade: another session server took {_socketPath} while the successor started; this one (pid " +
            $"{Environment.ProcessId}) keeps its terminals, for the windows already connected to it, and ends with the last of them");
    }

    private int? OtherPid()
    {
        try { return BeagleTerm.Utilities.LocalServerDiscovery.AskSocket(_socketPath)?.Pid; }
        catch { return null; }
    }
}
