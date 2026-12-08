using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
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
    internal static string? PredecessorInstanceId => PredecessorInstanceIds.Count > 0 ? PredecessorInstanceIds[0] : null;

    /// <summary>
    /// This daemon's lineage: every daemon whose terminals it holds by live upgrade, newest first (the donor,
    /// then the donor's donor, ...), bounded by <see cref="MaxLineage"/>. Empty for a daemon that was started,
    /// not adopted. A client reads it (<c>health</c>, <c>sm.connect</c>, the reconcile lists) to tell an
    /// upgrade from a restart: a record stamped with any of these ids was made under a daemon whose live
    /// terminals THIS one now runs, so its manager ids and process ids still mean the same things here.
    /// </summary>
    internal static IReadOnlyList<string> PredecessorInstanceIds { get; private set; } = [];

    /// <summary>How many predecessors a daemon remembers: a window away for longer than that many upgrades sees a restart.</summary>
    internal const int MaxLineage = 16;

    /// <summary>The adopter's lineage from the donor's id and the donor's own lineage: newest first, distinct, bounded.</summary>
    internal static IReadOnlyList<string> LineageOf(string donorInstanceId, IEnumerable<string>? donorLineage)
    {
        var lineage = new List<string>(MaxLineage);
        foreach (var id in new[] { donorInstanceId }.Concat(donorLineage ?? []))
        {
            if (string.IsNullOrEmpty(id) || lineage.Contains(id, StringComparer.Ordinal)) continue;
            lineage.Add(id);
            if (lineage.Count == MaxLineage) break;
        }
        return lineage;
    }

    /// <summary>
    /// Finished once the managers of a handover are rebuilt (<see cref="RebuildManagersAsync"/>); already
    /// finished for a daemon that adopted nothing. <c>sm.*</c>, and any request naming a handed manager, waits for it
    /// (<see cref="WaitForHandoverRebuildAsync"/>).
    /// </summary>
    private volatile Task _handoverRebuild = Task.CompletedTask;

    /// <summary>How long an <c>sm.*</c> request waits for the rebuild: the donor-exit wait (30s) plus building the runspaces.</summary>
    internal static readonly TimeSpan HandoverRebuildWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Holds an <c>sm.*</c> request until the managers a handover carried are rebuilt. The GUI's reconnect lands
    /// on this daemon as soon as the donor exits, and the rebuild starts only then: an <c>sm.connect</c> under a
    /// handed manager's key used to be able to build a SECOND manager beside it (a new id, so the window
    /// retired the old one and tombstoned its terminals), and an <c>sm.reconcile</c> / <c>sm.listProcesses</c>
    /// for the handed id answered "unknown manager" — which a client must read as a restart.
    /// </summary>
    private async Task WaitForHandoverRebuildAsync(JsonRpcRequest request)
    {
        var rebuild = _handoverRebuild;
        if (rebuild.IsCompleted || !HeldForHandoverRebuild(request, _handedManagerIds)) return;
        var method = request.Method;
        try { await rebuild.WaitAsync(HandoverRebuildWait).ConfigureAwait(false); }
        catch (TimeoutException) { ServerLog.Log($"live-upgrade: {method} stopped waiting for the session-manager rebuild"); }
        catch (Exception) { /* the rebuild logs its own failures */ }
    }

    /// <summary>Test seam: as if a handover carrying <paramref name="managerIds"/> were still being rebuilt until <paramref name="rebuild"/> ends.</summary>
    internal void HoldForHandoverRebuildForTests(Task rebuild, params string[] managerIds)
    {
        _handedManagerIds = new HashSet<string>(managerIds, StringComparer.Ordinal);
        _handoverRebuild = rebuild;
    }

    /// <summary>The ids of the session managers a handover carried, which the rebuild brings back under the same ids.</summary>
    private volatile IReadOnlySet<string> _handedManagerIds = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Whether a request waits for the rebuild: every <c>sm.*</c>, and any other request that names a handed
    /// manager. Those are <c>process.spawn</c>, a pane spawn and <c>process.list</c>, which look the manager up
    /// and would answer "Session manager not found" for an id that is only being rebuilt. A client reads that
    /// answer as a restart. <c>beaglectl op start</c> sends <c>process.spawn</c> with no <c>sm.*</c> before it,
    /// and so does a window that spawns before its reconnect's <c>sm.connect</c>. Requests keyed by process id
    /// (<c>process.attach</c> and the rest) are not held: the handed terminals are registered at adoption, and a
    /// window reattaches them at once, ahead of the rebuild, on purpose.
    /// </summary>
    internal static bool HeldForHandoverRebuild(JsonRpcRequest request, IReadOnlySet<string> handedManagerIds)
    {
        if (request.Method.StartsWith("sm.", StringComparison.Ordinal)) return true;
        if (handedManagerIds.Count == 0) return false;
        return request.GetStringParam("sessionManagerId") is { } smId && handedManagerIds.Contains(smId);
    }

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

        var outcome = await UpgradeAsync(path => StartAdopterProcess(command, path), CancellationToken.None);

        await ReplyThenStopAsync(() => client.ReplyAsync(request, outcome.Wire(InstanceId), ct), outcome.Upgraded,
            () => _onShutdownRequested?.Invoke("live upgrade"));
    }

    /// <summary>
    /// Answers the upgrade's requester, then — when the terminals were handed on — stops this daemon, WHETHER OR NOT
    /// the answer could be written. The requester is told <c>server.upgrading</c> before the reply and a window then
    /// drops this connection, which cancels the request's token: the reply threw, the stop after it never ran, and
    /// the donor lingered for good — an empty daemon still booking every agent slot its terminals had taken
    /// (its holds are owned by its pid), so the host's <c>agents</c> queue starved.
    /// </summary>
    internal static async Task ReplyThenStopAsync(Func<Task> reply, bool upgraded, Action stop)
    {
        try { await reply().ConfigureAwait(false); }
        catch (Exception ex) when (upgraded)
        {
            ServerLog.Log($"live-upgrade: the requester was not answered ({ex.GetType().Name}); stopping anyway");
        }
        finally
        {
            // After the reply: ending the run loop disposes this daemon, whose terminals are no longer its own.
            if (upgraded) stop();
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
        // Never in an install directory: a working directory pins the directory it is in, so a successor
        // in the donor's would hold the old install open (an installer renames, then deletes it), and one
        // in its own would block the NEXT install's swap. The user's home, as the Start Menu shortcut uses.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(home) ? home : Path.GetTempPath(),
        };
        var argv = new List<string>(command) { "--adopt", socketPath };
        if (OperatingSystem.IsLinux() && CommandTerminal.SetsidPath is { } setsid)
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

    /// <summary>
    /// Whether a replace of this daemon can be a live upgrade now, and which terminals would move
    /// (<see cref="Shutdown.LiveUpgradeReadiness"/>): the handover preflight over the terminals it would hand over.
    /// What it does not list keeps the full stop: pipes processes, a command's terminal, agent chats, runspaces.
    /// </summary>
    internal Shutdown.LiveUpgradeReadiness ReadinessForLiveUpgrade()
    {
        if (Volatile.Read(ref _upgrading) == 1) return Shutdown.LiveUpgradeReadiness.Unavailable("an upgrade is already in progress");
        var processes = _processHandler.HandoverCandidates();
        var sessions = _sessionHandler.HandoverCandidates();
        if (HandoverPreflight(processes, sessions) is { } why) return Shutdown.LiveUpgradeReadiness.Unavailable(why);
        var moving = new HashSet<string>(processes.Select(p => p.Id), StringComparer.Ordinal);
        var shells = _sessionManagers.Values.Count(sm => sm.ConnectionKind != BeagleTerm.Sessions.ConnectionKind.PsRemote);
        return new Shutdown.LiveUpgradeReadiness(true, null, moving, shells);
    }

    /// <summary>Why the terminals cannot be handed over, or null when they can.</summary>
    internal string? HandoverPreflight(IReadOnlyList<ManagedProcess> processes, IReadOnlyList<ManagedSession> sessions)
    {
        foreach (var p in processes)
            if (_sessionManagers.TryGetValue(p.Model.SessionManagerId, out var sm) && sm.ConnectionKind == BeagleTerm.Sessions.ConnectionKind.PsRemote)
                return "a terminal belongs to a remote PowerShell session";

        var connections = processes.Select(p => (Kind: "terminal", p.Id, p.Connection))
            .Concat(sessions.Select(s => (Kind: "session", s.Id, s.Connection))).ToList();
        var inHost = connections.Count(c => c.Connection is HostPtyConnection { Client.IsClosed: false });
        if (UsesHostWire(processes, sessions)) return null;
        if (inHost > 0)
        {
            var outside = connections.First(c => c.Connection is not HostPtyConnection);
            return $"{outside.Kind} {Short(outside.Id)} is not in the PTY host while others are; they cannot move together";
        }
        if (!OperatingSystem.IsLinux())
        {
            var first = connections[0];
            return $"{first.Kind} {Short(first.Id)} was started outside the PTY host (BEAGLE_PTY_HOST), so it cannot outlive this session server";
        }
        if (!UnixHandles.HasPidfd()) return "this kernel has no pidfd (Linux 5.3+ is needed)";
        if (!PortaPoller.IsBound) return "this build cannot bind the PTY poller";
        foreach (var c in connections)
            if (!CanHandOver(c.Connection)) return $"{c.Kind} {Short(c.Id)} cannot be read without blocking";
        return null;

        static string Short(string id) => id[..Math.Min(8, id.Length)];
    }

    /// <summary>
    /// Whether this handover goes by the PTY host (a manifest of host sessions over a pipe, any OS) rather
    /// than by descriptors (Linux): when every terminal is in a host, or off Linux, where nothing else can move.
    /// </summary>
    private static bool UsesHostWire(IReadOnlyList<ManagedProcess> processes, IReadOnlyList<ManagedSession> sessions)
    {
        var all = processes.Select(p => p.Connection).Concat(sessions.Select(s => s.Connection)).ToList();
        if (all.Count == 0) return !OperatingSystem.IsLinux();
        return all.All(c => c is HostPtyConnection { Client.IsClosed: false });
    }

    [SupportedOSPlatform("linux")]
    private static bool CanHandOver(Porta.Pty.IPtyConnection connection) =>
        connection.SupportsCancellableRead && (connection is AdoptedPtyConnection || PortaDescriptor.Of(connection) is not null);

    private async Task<UpgradeOutcome> UpgradeCoreAsync(Func<string, int> startAdopter, CancellationToken ct)
    {
        var processes = _processHandler.HandoverCandidates();
        var sessions = _sessionHandler.HandoverCandidates();
        if (HandoverPreflight(processes, sessions) is { } why) return new UpgradeOutcome(false, "preflight", why);

        var hostWire = UsesHostWire(processes, sessions);
        var format = hostWire ? HandoverManifest.HostFormat : HandoverManifest.Format;
        string? socketPath = null;
        Socket? listener = null;
        System.IO.Pipes.NamedPipeServerStream? pipeServer = null;
        IHandoverWire? channel = null;
        var frozen = new List<Func<Task>>();
        var temporaryFds = new List<int>();
        try
        {
            string adoptArg;
            if (hostWire)
            {
                var name = PipeHandoverWire.NewName();
                pipeServer = PipeHandoverWire.Listen(name);
                adoptArg = HandoverWire.PipePrefix + name;
            }
            else if (OperatingSystem.IsLinux())
            {
                socketPath = Path.Combine(Path.GetDirectoryName(_socketPath)!, "u-" + Guid.NewGuid().ToString("N")[..8]);
                listener = HandoverChannel.NewSocket();
                listener.Bind(new UnixDomainSocketEndPoint(socketPath));
                File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                listener.Listen(1);
                adoptArg = socketPath;
            }
            else
            {
                return new UpgradeOutcome(false, "preflight", "nothing on this platform can carry a handover without the PTY host");
            }

            int adopterPid;
            try { adopterPid = startAdopter(adoptArg); }
            catch (Exception ex)
            {
                ServerLog.Log($"live-upgrade: the successor did not start: {ex.GetType().Name}: {ex.Message}");
                return new UpgradeOutcome(false, "start", "the new session server did not start");
            }

            if (pipeServer is not null)
            {
                var wire = await PipeHandoverWire.AcceptAsync(pipeServer, adopterPid, AdopterConnectTimeout, ct).ConfigureAwait(false);
                if (wire is null) return new UpgradeOutcome(false, "connect", "the new session server never connected");
                channel = wire;
                pipeServer = null; // owned by the wire now
            }
            else if (OperatingSystem.IsLinux())
            {
                using var accept = CancellationTokenSource.CreateLinkedTokenSource(ct);
                accept.CancelAfter(AdopterConnectTimeout);
                Socket peer;
                try { peer = await listener!.AcceptAsync(accept.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new UpgradeOutcome(false, "connect", "the new session server never connected"); }
                var socketChannel = new HandoverChannel(peer);
                channel = socketChannel;
                var cred = UnixHandles.PeerCredentials(socketChannel.Fd);
                if (cred is not { } c || c.Uid != UnixHandles.getuid() || (adopterPid > 0 && c.Pid != adopterPid))
                    return new UpgradeOutcome(false, "connect", "the handover socket was reached by a process that is not the successor");
            }

            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(AdopterReadyTimeout);
            var hello = await channel!.ExpectAsync("hello", step.Token).ConfigureAwait(false);
            var formats = hello["format"]?.AsArray().Select(n => n?.GetValue<int>() ?? 0).ToHashSet() ?? [];
            if (!formats.Contains(format))
            {
                await channel.SendAsync("fail", new { reason = $"the donor writes format {format}" }, step.Token).ConfigureAwait(false);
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
                FormatVersion = format,
                DonorInstanceId = InstanceId,
                DonorLineage = [.. PredecessorInstanceIds],
                DonorPid = Environment.ProcessId,
                DonorBuild = typeof(SessionServer).Assembly.GetName().Version?.ToString(),
            };
            var managerIds = new HashSet<string>(StringComparer.Ordinal);
            // Frozen, so each host terminal's Consumed is final: exactly the bytes its snapshot holds.
            (int Master, int Pidfd, HostTerminal? Host) Place(Porta.Pty.IPtyConnection connection)
            {
                if (connection is HostPtyConnection h) return (-1, -1, new HostTerminal(h.PipeName, h.Session, h.Consumed));
                if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("a terminal outside the PTY host cannot move here");
                var (m, f) = HandleIndexes(connection, fds, temporaryFds);
                return (m, f, null);
            }
            foreach (var p in processes)
            {
                var (master, pidfd, host) = Place(p.Connection);
                manifest.Processes.Add(_processHandler.DescribeForHandover(p, master, pidfd, p.Pump.SnapshotForHandover(), host));
                managerIds.Add(p.Model.SessionManagerId);
            }
            foreach (var s in sessions)
            {
                var (master, pidfd, host) = Place(s.Connection);
                var (cols, rows) = s.Geometry;
                manifest.Sessions.Add(new HandedSession
                {
                    Id = s.Id, Name = s.Name, Command = s.Command, Cwd = s.Cwd, Pid = s.Pid,
                    MasterFd = master, Pidfd = pidfd, Cols = cols, Rows = rows,
                    Screen = s.SnapshotForHandover(), ExitCode = s.CollectedExitCode, Host = host,
                });
            }
            foreach (var id in managerIds)
            {
                if (_sessionManagers.TryGetValue(id, out var sm))
                    manifest.Managers.Add(new HandedManager(sm.Id, sm.IndexKey, sm.ConnectionKind.ToString(), sm.ConnectionUri, sm.Cwd));
                // Handed to THIS daemon and not rebuilt yet (the rebuild waits for the previous donor to exit): carried
                // on as it came. Dropping it here left the next daemon with terminals naming a manager nobody would
                // ever rebuild — sm.reconcile then said "unknown" and the window refused every keystroke.
                else if (_pendingRebuild.TryGetValue(id, out var pending))
                    manifest.Managers.Add(pending);
            }
            manifest = manifest with { FdCount = fds.Count };

            await channel.SendAsync("manifest", manifest, step.Token).ConfigureAwait(false);
            if (fds.Count > 0 && OperatingSystem.IsLinux() && channel is HandoverChannel withFds) withFds.SendFds(fds);
            if (OperatingSystem.IsLinux()) foreach (var fd in temporaryFds) UnixHandles.close(fd);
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
            if (OperatingSystem.IsLinux()) foreach (var fd in temporaryFds) UnixHandles.close(fd);
            foreach (var thaw in frozen)
            {
                try { await thaw().ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Log($"live-upgrade: a thaw failed: {ex.GetType().Name}"); }
            }
            channel?.Dispose();
            pipeServer?.Dispose();
            listener?.Dispose();
            if (socketPath is not null) try { File.Delete(socketPath); } catch { /* best effort */ }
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
    internal async Task ReleaseEndpointAsync()
    {
        // The listener only: the clients already connected (the upgrade's requester among them) stay served.
        _listenCts?.Cancel();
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
    internal void AdoptHandover(AdoptionPackage package)
    {
        var manifest = package.Manifest;
        PredecessorInstanceIds = LineageOf(manifest.DonorInstanceId, manifest.DonorLineage);
        var byManager = new Dictionary<string, List<ManagedProcess>>(StringComparer.Ordinal);
        for (var index = 0; index < manifest.Processes.Count; index++)
        {
            var handed = manifest.Processes[index];
            var connection = package.ProcessConnection(index);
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
        for (var index = 0; index < manifest.Sessions.Count; index++)
        {
            var handed = manifest.Sessions[index];
            var session = new ManagedSession(handed.Id, handed.Name, handed.Command, handed.Cwd,
                package.SessionConnection(index), Math.Max(1, handed.Cols), Math.Max(1, handed.Rows));
            session.SeedScreen(handed.Screen);
            if (!_sessionHandler.AdoptHandedOver(session))
                ServerLog.Log($"live-upgrade: session {handed.Id} was already registered; the handed copy is not adopted");
        }
        package.MarkAdopted();
        var managers = ManagersToRebuild(manifest);
        _pendingRebuild = managers.ToDictionary(m => m.Id, StringComparer.Ordinal);
        _handedManagerIds = new HashSet<string>(managers.Select(m => m.Id), StringComparer.Ordinal);
        _handoverRebuild = managers.Count == 0 ? Task.CompletedTask : RebuildManagersAsync(manifest, managers, byManager);
    }

    /// <summary>The managers of a handover not rebuilt yet, by id: what a second upgrade before the rebuild carries on.</summary>
    private volatile IReadOnlyDictionary<string, HandedManager> _pendingRebuild = new Dictionary<string, HandedManager>(StringComparer.Ordinal);

    /// <summary>
    /// Every manager a handover's terminals name, to be rebuilt under its id: the ones the donor handed, and one
    /// for each id a terminal names that the donor did not hand (an older donor, or a donor that no longer held
    /// it). The second has no index key — nothing in the handover says which key a window reconnects it under —
    /// so it is published unindexed: it exists so the id means what it meant (<c>sm.reconcile</c> says held,
    /// <c>sm.stop</c> finds its terminals), never as a shell a window reattaches by key.
    /// </summary>
    internal static List<HandedManager> ManagersToRebuild(HandoverManifest manifest)
    {
        var managers = manifest.Managers.Where(m => !string.IsNullOrEmpty(m.Id))
            .DistinctBy(m => m.Id, StringComparer.Ordinal).ToList();
        var handed = new HashSet<string>(managers.Select(m => m.Id), StringComparer.Ordinal);
        foreach (var group in manifest.Processes.Where(p => !string.IsNullOrEmpty(p.SessionManagerId))
                     .GroupBy(p => p.SessionManagerId, StringComparer.Ordinal))
        {
            if (!handed.Add(group.Key)) continue;
            ServerLog.Log($"live-upgrade: {group.Count()} terminal(s) name session manager {group.Key[..Math.Min(8, group.Key.Length)]}, " +
                "which the donor did not hand over; rebuilding it under the same id");
            var cwd = group.Select(p => p.LaunchCwd).FirstOrDefault(c => !string.IsNullOrEmpty(c));
            managers.Add(new HandedManager(group.Key, null, nameof(ConnectionKind.Local), null, cwd));
        }
        return managers;
    }

    /// <summary>
    /// Rebuilds the session managers that owned the handed terminals — once the donor has exited (its
    /// transcripts are flushed and its managers' timelines no longer written), or after 30s.
    /// </summary>
    private async Task RebuildManagersAsync(HandoverManifest manifest, IReadOnlyList<HandedManager> managers,
        Dictionary<string, List<ManagedProcess>> byManager)
    {
        await LiveUpgradeAdopter.WaitForExitAsync(manifest.DonorPid, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        if (RebuildGateForTests is { } gate) await gate.ConfigureAwait(false);
        foreach (var handed in managers)
        {
            // Handed on again before this ran: the next daemon carries the record (_pendingRebuild) and rebuilds it.
            if (Volatile.Read(ref _disposed) == 1 || HandedOver) return;
            var processes = byManager.TryGetValue(handed.Id, out var list) ? list : [];
            try { await _smHandler.RebuildForHandoverAsync(handed, processes, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"live-upgrade: rebuild of {handed.Id[..Math.Min(8, handed.Id.Length)]} failed: {ex.GetType().Name}"); }
        }
        // Rebuilt managers are this daemon's own now; one whose rebuild failed stays a record a next handover carries.
        _pendingRebuild = _pendingRebuild.Where(kv => !_sessionManagers.ContainsKey(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    /// <summary>Test seam: the rebuild waits for this as for a donor that has not exited (in-process the donor never "exits").</summary>
    internal Task? RebuildGateForTests { get; set; }

    /// <summary>Test seam: the pending-rebuild records a handover to the next daemon would carry.</summary>
    internal IReadOnlyDictionary<string, HandedManager> PendingRebuildForTests => _pendingRebuild;
}
