using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Live upgrade: replacing this daemon with a newer one without ending a terminal
/// (docs/design/live-upgrade.md). This file is the donor's side (<c>server.upgrade</c>) and the
/// adopter's last step (<see cref="AdoptHandover"/>); the wire is <see cref="HandoverChannel"/>.
/// </summary>
public sealed partial class SessionServer
{
    internal const string UpgradeMethod = "server.upgrade";

    /// <summary>The donor's instance id when this daemon was adopted from one, else null (<c>health</c>).</summary>
    internal static string? PredecessorInstanceId { get; private set; }

    /// <summary>The arguments the daemon was started with (its mode), so an upgrade starts its successor the same way.</summary>
    internal static string[] LaunchArgs { get; set; } = [];

    /// <summary>True once this daemon has handed its terminals on: its exit must not touch what its successor now owns.</summary>
    public bool HandedOver { get; private set; }

    private int _upgrading;

    internal static readonly TimeSpan AdopterConnectTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan AdopterReadyTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan AdopterServingTimeout = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan FreezeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>What <c>server.upgrade</c> answers.</summary>
    internal sealed record UpgradeOutcome(bool Upgraded, string? Stage = null, string? Reason = null,
        int? Pid = null, string? InstanceId = null, int Moved = 0)
    {
        public object Wire(string donor) => Upgraded
            ? new { upgraded = true, pid = Pid, instanceId = InstanceId, predecessorInstanceId = donor, moved = Moved }
            : new { upgraded = false, stage = Stage, reason = Reason, instanceId = donor };
    }

    /// <summary>
    /// <c>server.upgrade {command?: [path, ...args]} | {program?: [path, ...]}</c>: hands every terminal to a
    /// new daemon started from <c>command</c> — or <c>program</c> with this daemon's own arguments, or by
    /// default this daemon's own binary and arguments — then stops. Refused to
    /// terminals, as a shutdown is. The reply is written before this daemon's run loop ends.
    /// </summary>
    private async Task HandleServerUpgrade(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (Shutdown.ShutdownRpcHandler.WhyRefused(client, request, out _) is { } refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "terminal-refused" }, ct);
            return;
        }
        string[]? command = null;
        if (request.GetParam("command") is { ValueKind: JsonValueKind.Array } array)
        {
            command = array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "").ToArray();
            if (command.Length == 0 || command.Any(string.IsNullOrEmpty))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "command is a non-empty array of strings", new { reason = "bad-command" }, ct);
                return;
            }
        }
        // `program`: a new binary with THIS daemon's arguments (what a deploy asks: "become this build").
        if (command is null && request.GetParam("program") is { ValueKind: JsonValueKind.Array } program)
        {
            var head = program.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "").ToArray();
            if (head.Length == 0 || head.Any(string.IsNullOrEmpty))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "program is a non-empty array of strings", new { reason = "bad-command" }, ct);
                return;
            }
            command = [.. head, .. WithoutAdopt(LaunchArgs)];
        }
        command ??= DefaultSuccessorCommand();

        UpgradeOutcome outcome;
        if (!OperatingSystem.IsLinux())
            outcome = new UpgradeOutcome(false, "preflight", "a live upgrade is not supported on this platform yet");
        else
            outcome = await UpgradeAsync(path => StartAdopterProcess(command, path), CancellationToken.None);

        if (!request.IsNotification) await client.ReplyAsync(request, outcome.Wire(InstanceId), ct);
        if (outcome.Upgraded)
        {
            // After the reply: ending the run loop disposes this daemon, whose terminals are no longer its own.
            _onShutdownRequested?.Invoke("live upgrade");
        }
    }

    /// <summary>This daemon's own binary and mode: what an upgrade to "the build on disk" starts.</summary>
    internal static string[] DefaultSuccessorCommand() => [.. LiveUpgradeClient.OwnProgram(), .. WithoutAdopt(LaunchArgs)];

    internal static string[] WithoutAdopt(IReadOnlyList<string> args)
    {
        var kept = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--adopt") { i++; continue; }
            kept.Add(args[i]);
        }
        return kept.ToArray();
    }

    /// <summary>Starts the successor in its own session (setsid, when the host has it) so nothing of the donor's ends it.</summary>
    private static int StartAdopterProcess(string[] command, string socketPath)
    {
        var psi = new ProcessStartInfo { UseShellExecute = false };
        var argv = new List<string>(command) { "--adopt", socketPath };
        if (CommandTerminal.SetsidPath is { } setsid)
        {
            psi.FileName = setsid;
            foreach (var a in argv) psi.ArgumentList.Add(a);
        }
        else
        {
            psi.FileName = argv[0];
            foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        }
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("the successor did not start");
        return process.Id;
    }

    /// <summary>
    /// The donor: runs the whole exchange of docs/design/live-upgrade.md §5.2 and answers whether the
    /// terminals now belong to the successor. Every failure before <c>serving</c> leaves this daemon
    /// exactly as it was (thawed, endpoint re-bound). <paramref name="startAdopter"/> is given the
    /// handover socket path and returns the successor's pid (0 when it is not a process of its own: the tests).
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal async Task<UpgradeOutcome> UpgradeAsync(Func<string, int> startAdopter, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _upgrading, 1) == 1) return new UpgradeOutcome(false, "preflight", "an upgrade is already in progress");
        try
        {
            return await UpgradeCoreAsync(startAdopter, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!HandedOver) Volatile.Write(ref _upgrading, 0);
        }
    }

    /// <summary>Why the terminals cannot be handed over, or null when they can.</summary>
    [SupportedOSPlatform("linux")]
    internal string? HandoverPreflight(IReadOnlyList<ManagedProcess> processes, IReadOnlyList<ManagedSession> sessions)
    {
        if (!UnixHandles.HasPidfd()) return "this kernel has no pidfd (Linux 5.3+ is needed)";
        if (!PortaPoller.IsBound) return "this build cannot bind the PTY poller";
        foreach (var p in processes)
        {
            if (!CanHandOver(p.Connection)) return $"terminal {p.Id[..Math.Min(8, p.Id.Length)]} cannot be read without blocking";
            if (_sessionManagers.TryGetValue(p.Model.SessionManagerId, out var sm) && sm.ConnectionKind == BeagleTerm.Sessions.ConnectionKind.PsRemote)
                return "a terminal belongs to a remote PowerShell session";
        }
        foreach (var s in sessions)
            if (!CanHandOver(s.Connection)) return $"session {s.Id[..Math.Min(8, s.Id.Length)]} cannot be read without blocking";
        return null;
    }

    [SupportedOSPlatform("linux")]
    private static bool CanHandOver(Porta.Pty.IPtyConnection connection) =>
        connection.SupportsCancellableRead && (connection is AdoptedPtyConnection || PortaDescriptor.Of(connection) is not null);

    [SupportedOSPlatform("linux")]
    private async Task<UpgradeOutcome> UpgradeCoreAsync(Func<string, int> startAdopter, CancellationToken ct)
    {
        var processes = _processHandler.HandoverCandidates();
        var sessions = _sessionHandler.HandoverCandidates();
        if (HandoverPreflight(processes, sessions) is { } why) return new UpgradeOutcome(false, "preflight", why);

        var socketPath = Path.Combine(Path.GetDirectoryName(_socketPath)!, "u-" + Guid.NewGuid().ToString("N")[..8]);
        using var listener = HandoverChannel.NewSocket();
        HandoverChannel? channel = null;
        var frozen = new List<Func<Task>>();
        var temporaryFds = new List<int>();
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(1);

            int adopterPid;
            try { adopterPid = startAdopter(socketPath); }
            catch (Exception ex)
            {
                ServerLog.Log($"live-upgrade: the successor did not start: {ex.GetType().Name}: {ex.Message}");
                return new UpgradeOutcome(false, "start", "the new session server did not start");
            }

            using (var accept = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                accept.CancelAfter(AdopterConnectTimeout);
                Socket peer;
                try { peer = await listener.AcceptAsync(accept.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new UpgradeOutcome(false, "connect", "the new session server never connected"); }
                channel = new HandoverChannel(peer);
                var cred = UnixHandles.PeerCredentials(channel.Fd);
                if (cred is not { } c || c.Uid != UnixHandles.getuid() || (adopterPid > 0 && c.Pid != adopterPid))
                    return new UpgradeOutcome(false, "connect", "the handover socket was reached by a process that is not the successor");
            }

            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(AdopterReadyTimeout);
            var hello = await channel.ExpectAsync("hello", step.Token).ConfigureAwait(false);
            var formats = hello["format"]?.AsArray().Select(n => n?.GetValue<int>() ?? 0).ToHashSet() ?? [];
            if (!formats.Contains(HandoverManifest.Format))
            {
                await channel.SendAsync("fail", new { reason = $"the donor writes format {HandoverManifest.Format}" }, step.Token).ConfigureAwait(false);
                return new UpgradeOutcome(false, "format", "the new session server cannot read this one's handover format");
            }

            // Freeze: after this nothing reads the terminals until the adopter does (or a thaw).
            var freezes = processes.Select(async p => (Ok: await p.FreezeAsync(FreezeTimeout).ConfigureAwait(false), Thaw: (Func<Task>)p.ThawAsync))
                .Concat(sessions.Select(async s => (Ok: await s.FreezeAsync(FreezeTimeout).ConfigureAwait(false), Thaw: (Func<Task>)s.ThawAsync)));
            var results = await Task.WhenAll(freezes).ConfigureAwait(false);
            frozen.AddRange(results.Select(r => r.Thaw));
            if (results.Any(r => !r.Ok)) return new UpgradeOutcome(false, "freeze", "a terminal's read did not stop in time");

            var fds = new List<int>();
            var manifest = new HandoverManifest
            {
                DonorInstanceId = InstanceId,
                DonorPid = Environment.ProcessId,
                DonorBuild = typeof(SessionServer).Assembly.GetName().Version?.ToString(),
            };
            var managerIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in processes)
            {
                var (master, pidfd) = HandleIndexes(p.Connection, fds, temporaryFds);
                manifest.Processes.Add(_processHandler.DescribeForHandover(p, master, pidfd, p.Pump.SnapshotForHandover()));
                managerIds.Add(p.Model.SessionManagerId);
            }
            foreach (var s in sessions)
            {
                var (master, pidfd) = HandleIndexes(s.Connection, fds, temporaryFds);
                var (cols, rows) = s.Geometry;
                manifest.Sessions.Add(new HandedSession
                {
                    Id = s.Id, Name = s.Name, Command = s.Command, Cwd = s.Cwd, Pid = s.Pid,
                    MasterFd = master, Pidfd = pidfd, Cols = cols, Rows = rows,
                    Screen = s.SnapshotForHandover(), ExitCode = s.CollectedExitCode,
                });
            }
            foreach (var id in managerIds)
            {
                if (!_sessionManagers.TryGetValue(id, out var sm)) continue;
                manifest.Managers.Add(new HandedManager(sm.Id, sm.IndexKey, sm.ConnectionKind.ToString(), sm.ConnectionUri, sm.Cwd));
            }
            manifest = manifest with { FdCount = fds.Count };

            await channel.SendAsync("manifest", manifest, step.Token).ConfigureAwait(false);
            if (fds.Count > 0) channel.SendFds(fds);
            foreach (var fd in temporaryFds) UnixHandles.close(fd);
            temporaryFds.Clear();
            await channel.ExpectAsync("ready", step.Token).ConfigureAwait(false);
            if (LiveUpgradeFaults.Is("donor-after-ready")) throw new IOException("injected: donor failure after ready");

            // ── The endpoint goes to the successor. The terminals stay ours until it serves. ──
            var moved = new HashSet<string>(manifest.Processes.Select(p => p.Id), StringComparer.Ordinal);
            await NotifyAllBoundedAsync(_clients.Values.ToArray(), JsonRpcProtocol.SerializeNotification("server.upgrading", new
            {
                instanceId = InstanceId,
                successorPid = adopterPid > 0 ? adopterPid : (int?)null,
                moved = moved.Count + manifest.Sessions.Count,
            }), ShutdownNotifyBound).ConfigureAwait(false);
            await ReleaseEndpointAsync().ConfigureAwait(false);
            SaveState();
            // What does not move (runspaces, pipes processes, agent chats) is cut off: the ledger brings it back.
            _shutdown.RecordAtFinalStop();
            _processHandler.Ledger?.DropHandedOver(moved);

            UpgradeOutcome LetGo(int? pid, string? instance)
            {
                // The successor holds every terminal now. Let go of them without a signal.
                HandedOver = true;
                foreach (var p in processes) _processHandler.ForgetHandedOver(p);
                foreach (var s in sessions) _sessionHandler.ForgetHandedOver(s);
                frozen.Clear();
                ServerLog.Log($"live-upgrade: handed {processes.Count} terminal(s) and {sessions.Count} session(s) to pid {pid} ({instance})");
                return new UpgradeOutcome(true, Pid: pid, InstanceId: instance, Moved: processes.Count + sessions.Count);
            }

            try
            {
                await channel.SendAsync("released", null, step.Token).ConfigureAwait(false);
                using var serve = CancellationTokenSource.CreateLinkedTokenSource(ct);
                serve.CancelAfter(AdopterServingTimeout);
                var serving = await channel.ExpectAsync("serving", serve.Token).ConfigureAwait(false);
                return LetGo(serving["pid"]?.GetValue<int>(), serving["instanceId"]?.GetValue<string>());
            }
            catch (Exception ex)
            {
                // The successor did not say it serves. Until proven otherwise everything is still ours:
                // our copies of every master and pidfd were never closed, so even a successor that died
                // holding them ended nothing. Take the endpoint back.
                ServerLog.Log($"live-upgrade: no 'serving' from the successor ({ex.GetType().Name}: {ex.Message}); reclaiming");
                // What RecordAtFinalStop wrote is not cut off after all; forgotten before the re-bind,
                // which (in local mode) relaunches what the ledger lists.
                _processHandler.Ledger?.ForgetOwn();
                if (!await ReclaimEndpointAsync().ConfigureAwait(false))
                {
                    // The socket is held by a live daemon: the successor IS serving, and only its last
                    // message was lost. Thawing now would read every terminal twice; it has them.
                    ServerLog.Log("live-upgrade: the successor holds the endpoint; treating the handover as complete");
                    return LetGo(adopterPid > 0 ? adopterPid : null, null);
                }
                return new UpgradeOutcome(false, "serving", "the new session server did not start serving; this one carries on");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"live-upgrade: handover failed: {ex.GetType().Name}: {ex.Message}");
            var stage = ex is HandoverRefusedException ? "refused" : ex is OperationCanceledException ? "timeout" : "exchange";
            return new UpgradeOutcome(false, stage, ex is HandoverRefusedException ? ex.Message : "the handover did not complete; this session server carries on");
        }
        finally
        {
            foreach (var fd in temporaryFds) UnixHandles.close(fd);
            foreach (var thaw in frozen)
            {
                try { await thaw().ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Log($"live-upgrade: a thaw failed: {ex.GetType().Name}"); }
            }
            channel?.Dispose();
            try { File.Delete(socketPath); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Adds a terminal's master and pidfd to the descriptor list and returns their indexes. A pidfd for
    /// a child this daemon spawned is opened now, while it is still the parent (so the pid is the child's);
    /// one that already exited gets -1. An adopted terminal passes on the pidfd it was given.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static (int Master, int Pidfd) HandleIndexes(Porta.Pty.IPtyConnection connection, List<int> fds, List<int> temporary)
    {
        int raw;
        int pidfd;
        if (connection is AdoptedPtyConnection adopted)
        {
            raw = adopted.MasterFd;
            pidfd = adopted.HasExited ? -1 : adopted.Pidfd;
        }
        else
        {
            raw = -1;
            PortaDescriptor.Of(connection)!.With(fd => { raw = fd; return true; });
            pidfd = connection.HasExited ? -1 : UnixHandles.PidfdOpen(connection.Pid);
            if (pidfd >= 0) temporary.Add(pidfd);
        }
        fds.Add(raw);
        var master = fds.Count - 1;
        if (pidfd < 0) return (master, -1);
        fds.Add(pidfd);
        return (master, fds.Count - 1);
    }

    /// <summary>
    /// Gives the socket path to the successor: the listener and the program-question endpoint close,
    /// and the socket, pid and key files go — and this daemon's exit will no longer delete them.
    /// </summary>
    private async Task ReleaseEndpointAsync()
    {
        _acceptCts?.Cancel();
        try { _listener?.Close(); } catch { }
        if (_acceptTask is { } accept)
        {
            try { await accept.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        if (_pqListener is { } pq)
        {
            try { await pq.DisposeAsync().ConfigureAwait(false); } catch { }
            _pqListener = null;
        }
        if (_boundSocket)
        {
            try { if (File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
            if (!_localMode)
            {
                try { if (File.Exists(_pidPath)) File.Delete(_pidPath); } catch { }
                try { if (File.Exists(_authKeyPath)) File.Delete(_authKeyPath); } catch { }
            }
        }
        _boundSocket = false;
    }

    /// <summary>An adopter that could not finish lets the socket go before telling the donor to carry on.</summary>
    internal Task AbandonEndpointAsync() => ReleaseEndpointAsync();

    /// <summary>
    /// The successor failed after <see cref="ReleaseEndpointAsync"/>: bind again and carry on. False only
    /// when a live daemon holds the socket — the successor, serving after all.
    /// </summary>
    private async Task<bool> ReclaimEndpointAsync()
    {
        try
        {
            if (_localMode) await StartLocalAsync().ConfigureAwait(false);
            else await StartAsync().ConfigureAwait(false);
            return true;
        }
        catch (SocketInUseException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // The terminals are still served to the clients already connected, and still ours; only new
            // connections cannot reach this daemon. Logged loudly: the host needs a reconnect to recover.
            ServerLog.Log($"live-upgrade: re-binding the endpoint FAILED ({ex.GetType().Name}: {ex.Message})");
            return true;
        }
    }

    /// <summary>
    /// The adopter's last step, after this daemon has bound the socket: every handed terminal becomes
    /// a <see cref="ManagedProcess"/> / <see cref="ManagedSession"/> of this daemon over its adopted
    /// connection, seeded with the donor's screen, and starts reading. Session managers are rebuilt in
    /// the background once the donor has exited (see <see cref="RebuildManagersAsync"/>).
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal void AdoptHandover(AdoptionPackage package)
    {
        var manifest = package.Manifest;
        PredecessorInstanceId = manifest.DonorInstanceId;
        var byManager = new Dictionary<string, List<ManagedProcess>>(StringComparer.Ordinal);
        foreach (var handed in manifest.Processes)
        {
            var connection = package.Connection(handed.MasterFd);
            var model = new ProcessModel
            {
                Id = handed.Id,
                SessionManagerId = handed.SessionManagerId,
                Pid = handed.Pid,
                Kind = ProcessKind.Pty,
                Command = handed.Command,
                Args = handed.Args,
                Name = handed.Name ?? Path.GetFileName(handed.Command),
                Cols = handed.Cols,
                Rows = handed.Rows,
                StartedAt = handed.StartedAt,
            };
            var managed = new ManagedProcess(model, connection, _processHandler.OnProcessExited, hasScreen: true)
            {
                UnderJobParent = handed.UnderJobParent,
                LaunchCwd = handed.LaunchCwd,
                RunOnce = handed.RunOnce,
                EndsWithParent = handed.EndsWithParent,
                RelaunchSpec = handed.RelaunchSpec,
                RelaunchAttempt = handed.RelaunchAttempt,
                PriorOperationIds = handed.PriorOperationIds ?? [],
            };
            managed.SeedScreen(handed.Screen);
            if (handed.CellWidth is { } w && handed.CellHeight is { } h) managed.RestoreCellSize(new CellPixelSize(w, h));
            _processHandler.AdoptHandedOver(managed, handed);
            if (!byManager.TryGetValue(handed.SessionManagerId, out var list)) byManager[handed.SessionManagerId] = list = [];
            list.Add(managed);
        }
        foreach (var handed in manifest.Sessions)
        {
            var session = new ManagedSession(handed.Id, handed.Name, handed.Command, handed.Cwd,
                package.Connection(handed.MasterFd), Math.Max(1, handed.Cols), Math.Max(1, handed.Rows));
            session.SeedScreen(handed.Screen);
            if (!_sessionHandler.AdoptHandedOver(session))
                ServerLog.Log($"live-upgrade: session {handed.Id} was already registered; the handed copy is not adopted");
        }
        package.MarkAdopted();
        _ = RebuildManagersAsync(manifest, byManager);
    }

    /// <summary>
    /// Rebuilds the session managers that owned the handed terminals — once the donor has exited (its
    /// transcripts are flushed and its managers' timelines no longer written), or after 30s.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private async Task RebuildManagersAsync(HandoverManifest manifest, Dictionary<string, List<ManagedProcess>> byManager)
    {
        await LiveUpgradeAdopter.WaitForExitAsync(manifest.DonorPid, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        foreach (var handed in manifest.Managers)
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            var processes = byManager.TryGetValue(handed.Id, out var list) ? list : [];
            try { await _smHandler.RebuildForHandoverAsync(handed, processes, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"live-upgrade: rebuild of {handed.Id[..Math.Min(8, handed.Id.Length)]} failed: {ex.GetType().Name}"); }
        }
    }
}
