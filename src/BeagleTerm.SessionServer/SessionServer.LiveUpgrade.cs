using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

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

    /// <summary>In one test process every server has the same instance id, and a server that once adopted leaves its lineage behind.</summary>
    internal static void ForgetLineageForTests() => PredecessorInstanceIds = [];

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
    // Giving up here builds a second manager beside the one being rebuilt, and the window retires the first with its
    // terminals. So it is long: the client hears $/progress meanwhile, and a busy machine took over a minute.
    internal static readonly TimeSpan HandoverRebuildWait = TimeSpan.FromMinutes(5);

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
    /// answer as a restart. <c>bctl op start</c> sends <c>process.spawn</c> with no <c>sm.*</c> before it,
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

    /// <summary>Done when no upgrade is under way: it was handed over, or everything a failed one changed is taken back.</summary>
    private Task _upgradeDecided = Task.CompletedTask;

    /// <summary>
    /// How long the end of this server waits for that. The terminals die with this server unless they were handed over, and
    /// the successor may be saying so right now. Less than a stopper's patience (<c>LocalServerDiscovery.GracePeriod</c>).
    /// </summary>
    internal TimeSpan HandoverStopBound { get; set; } = TimeSpan.FromSeconds(3);

    private async Task HandoverDecidedAsync()
    {
        Task decided;
        bool told;
        lock (_endMarks) (decided, told) = (_upgradeDecided, _handoverStep is HandoverStep.Told);
        // Not told yet that the path is free, the successor cannot have taken anything over: there is no word to wait for.
        if (told && await Task.WhenAny(decided, Task.Delay(HandoverStopBound)).ConfigureAwait(false) == decided) return;
        var bound = CallOffBound;
        if (CallOffHandover() is var (callOff, wasTold))
        {
            // Never told, the successor has nothing that must be ended first, and this server does not outlast its stopper's patience.
            if (!wasTold) bound = HandoverStopBound;
            ServerLog.Log("live-upgrade: this server stops, so the hand-over is called off; what runs here is recorded as cut off");
            await callOff.CancelAsync().ConfigureAwait(false);
        }
        if (await Task.WhenAny(decided, Task.Delay(bound)).ConfigureAwait(false) != decided)
            ServerLog.Log($"live-upgrade: the hand-over did not end within {bound.TotalSeconds:0}s; this server stops regardless");
    }

    /// <summary>
    /// Whose the terminals are while an upgrade runs. A stop and the successor's word can come at the same moment, and only one
    /// of them may win: every step is taken under <see cref="_endMarks"/>.
    /// </summary>
    private enum HandoverStep
    {
        None,
        /// <summary>The successor was not told yet that it may take over. A stop from here on calls the hand-over off.</summary>
        Preparing,
        /// <summary>It was told, and may be taking them over now.</summary>
        Told,
        /// <summary>It serves: they are not this server's any more.</summary>
        LetGo,
        /// <summary>This server ends and takes them down with it: the successor must not have them.</summary>
        CalledOff,
    }

    private HandoverStep _handoverStep;
    private CancellationTokenSource? _callOff;

    /// <summary>How long the end of this server waits for a hand-over it called off, or for the last steps of one that succeeded.</summary>
    private static readonly TimeSpan CallOffBound = TimeSpan.FromSeconds(30);

    /// <summary>This server has begun to end. A step that must not follow that reads it under <see cref="_endMarks"/>.</summary>
    private bool IsEnding => _goingDown || Volatile.Read(ref _disposed) == 1;

    private bool IsCalledOff
    {
        get { lock (_endMarks) return _handoverStep is HandoverStep.CalledOff; }
    }

    /// <summary>The stop wins, unless the successor already serves. Returns what ends the steps still under way, and whether the successor had been told.</summary>
    private (CancellationTokenSource CallOff, bool Told)? CallOffHandover()
    {
        lock (_endMarks)
        {
            if (_handoverStep is not (HandoverStep.Preparing or HandoverStep.Told)) return null;
            var told = _handoverStep is HandoverStep.Told;
            _handoverStep = HandoverStep.CalledOff;
            return (_callOff!, told);
        }
    }

    private const string StoppingStage = "stopping", Stopping = "this session server is stopping";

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

        var start = StartAdopterForTests ?? StartAdopterProcess;
        // What this upgrade will cut off, read before the handover (the successor sees only what moved). Posted after a
        // handover only when something was cut: an upgrade that impacts nothing says nothing (LiveUpgradePolicy).
        var cut = UpgradeCutLinesNow();
        var outcome = await UpgradeAsync(path => start(command, path), CancellationToken.None);
        if (outcome.Upgraded && cut.Count > 0) _hostNotices?.UpgradedWithCuts(cut);
        // Both are counted from the log: which of them is worth removing next is told by how often it happens.
        if (!outcome.Upgraded) ServerLog.Log($"live-upgrade: refused at {outcome.Stage}: {outcome.Reason}");
        else if (cut.Count > 0) ServerLog.Log($"live-upgrade: cut off {cut.Count}");

        try
        {
            // Not on the request's token: the answer is what the requester (a deploy, an installer) decides by, and
            // a requester that has gone makes the write return at once (the client is faulted), never throw.
            if (!request.IsNotification) await client.ReplyAsync(request, outcome.Wire(InstanceId), CancellationToken.None);
        }
        finally
        {
            // After the reply, and whether or not it could be written: a daemon that handed its terminals on owns
            // nothing any more, and one that stays is a second daemon still parent of every shell, holding every
            // master and its fleet holds. Ending the run loop disposes this daemon, whose terminals are no longer its own.
            if (outcome.Upgraded)
            {
                if (!await _handoverGate.SettledAsync(PassOnTimeout).ConfigureAwait(false))
                    ServerLog.Log($"live-upgrade: {_handoverGate.Unsettled} request(s) were not answered before this session server stopped");
                EndAfterHandover();
            }
        }
    }

    /// <summary>
    /// The lines a host notice names for what a live upgrade, starting now, cuts off: empty when it impacts nothing
    /// (the daemon's own live preview, <see cref="Shutdown.ShutdownPreview.NoImpact"/>). Never throws: a preview that
    /// cannot be read posts nothing rather than failing the upgrade.
    /// </summary>
    internal IReadOnlyList<string> UpgradeCutLinesNow() => UpgradeCutLines(_shutdown);

    /// <inheritdoc cref="UpgradeCutLinesNow"/>
    internal static IReadOnlyList<string> UpgradeCutLines(Shutdown.ShutdownPlanner? planner)
    {
        try
        {
            if (planner is null) return [];
            var p = planner.Preview(liveUpgrade: true);
            if (p.NoImpact) return [];
            return new BeagleTerm.Utilities.UpgradeImpact(p.Live, p.LiveUnavailable, p.Moving, p.Total, p.Working, p.NeedsInput,
                p.Commands, p.Chats, p.Shells, p.Cuts, StampedNoImpact: false).Phrases(past: true);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"live-upgrade: what the upgrade cuts off could not be read: {ex.GetType().Name}");
            return [];
        }
    }

    /// <summary>Test seam: starts the successor instead of a real process (returns its pid, 0 for none).</summary>
    internal Func<string[], string, int>? StartAdopterForTests { get; set; }

    /// <summary>
    /// How long a daemon that handed over gives its own teardown before it exits regardless (<c>Program</c>): it holds
    /// nothing a successor needs, and every master it still has open is held by the successor too, so exiting can
    /// hang nothing up.
    /// </summary>
    public static readonly TimeSpan HandedOverDisposeBound = TimeSpan.FromSeconds(15);

    private void EndAfterHandover()
    {
        if (_onShutdownRequested is { } stop)
        {
            ServerLog.Log("live-upgrade: handed over; this session server stops now");
            stop("live upgrade");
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
        var psi = AdopterStartInfo(command, socketPath, BeagleTerm.Utilities.PathSettings.Current);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("the successor did not start");
        return process.Id;
    }

    /// <summary>How the successor is started.</summary>
    internal static ProcessStartInfo AdopterStartInfo(string[] command, string socketPath, BeagleTerm.Utilities.PathSettings settings)
    {
        // Never in an install directory: a working directory pins the directory it is in, so a successor
        // in the donor's would hold the old install open (an installer renames, then deletes it), and one
        // in its own would block the NEXT install's swap. Nor under ~: it is the daemon, and goes where
        // every daemon launch puts it (LaunchDirectory.ForDaemon).
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = LaunchDirectory.ForDaemon(),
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
        // This server started again: on a host without ICU it needs the same fallback to start at all.
        GlobalizationFallback.ApplyTo(psi.Environment);
        // Its runtime endpoints go where every launch's do. Not for a build that would keep the redirect: its terminals
        // would get the private TMPDIR, and without XDG_RUNTIME_DIR it would bind its socket inside it.
        if (BeagleTerm.Utilities.RuntimeTempDirectory.IsKnownTo(command)) BeagleTerm.Utilities.RuntimeTempDirectory.ApplyTo(psi.Environment, settings);
        return psi;
    }

    /// <summary>
    /// The donor: runs the whole exchange of docs/design/live-upgrade.md §5.2 and answers whether the
    /// terminals now belong to the successor. Every failure before <c>serving</c> leaves this daemon
    /// exactly as it was (thawed, endpoint re-bound). <paramref name="startAdopter"/> is given the
    /// handover socket path and returns the successor's pid (0 when it is not a process of its own: the tests).
    /// </summary>
    internal async Task<UpgradeOutcome> UpgradeAsync(Func<string, int> startAdopter, CancellationToken ct)
    {
        // What a crash left is brought in first: a successor is handed what this server holds and looks for nothing else.
        // Only then is the rebuild waited for (taking over the rest queues behind it). Otherwise a manager still to be
        // rebuilt is handed on as it was received (ManagersToHand): waiting held an upgrade, with no bound, behind work
        // its successor does again. What a holder of remote terminals has is not waited for: the successor asks every holder itself.
        if (!NothingLeftHere) await _handoverRebuild.WaitAsync(ct).ConfigureAwait(false);
        await RetryLeftAsync(ct).ConfigureAwait(false);
        if (!NothingLeftHere) return new UpgradeOutcome(false, "preflight", "terminals from before a crash are still being reconnected");
        lock (_adoptLock)
            if (Interlocked.Exchange(ref _upgrading, 1) == 1) return new UpgradeOutcome(false, "preflight", "an upgrade is already in progress");
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Not disposed: the end of this server may be cancelling it at that moment.
        var callOff = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_endMarks)
        {
            if (IsEnding)
            {
                Volatile.Write(ref _upgrading, 0);
                return new UpgradeOutcome(false, StoppingStage, Stopping);
            }
            (_upgradeDecided, _callOff, _handoverStep) = (decided.Task, callOff, HandoverStep.Preparing);
        }
        try
        {
            // A look at the path that began before this could bind it again just after it was released to the successor, and this
            // server would then take its own answer there for another's. A later look finds the upgrade and does nothing.
            await _endpointGate.WaitAsync(callOff.Token).ConfigureAwait(false);
            _endpointGate.Release();
            return await HandOverAsync(startAdopter, callOff.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsCalledOff)
        {
            return new UpgradeOutcome(false, StoppingStage, Stopping);
        }
        finally
        {
            lock (_endMarks)
            {
                _callOff = null;
                if (!HandedOver) _handoverStep = HandoverStep.None;
            }
            if (!HandedOver) Volatile.Write(ref _upgrading, 0);
            decided.SetResult();
        }
    }

    /// <summary>
    /// Whether a replace of this daemon can be a live upgrade now, and which terminals would move
    /// (<see cref="Shutdown.LiveUpgradeReadiness"/>): the handover preflight over the terminals it would hand over.
    /// A pipes process (<c>/claude</c>) the PTY host runs is listed: it moves. What it does not list keeps the full stop:
    /// a pipes process spawned directly (no host, or one without <c>stdio</c>), a command's terminal, agent chats, runspaces.
    /// </summary>
    internal Shutdown.LiveUpgradeReadiness ReadinessForLiveUpgrade()
    {
        if (Volatile.Read(ref _upgrading) == 1) return Shutdown.LiveUpgradeReadiness.Unavailable("an upgrade is already in progress");
        var processes = _processHandler.HandoverCandidates();
        var sessions = _sessionHandler.HandoverCandidates();
        if (HandoverPreflight(processes, sessions) is { } why) return Shutdown.LiveUpgradeReadiness.Unavailable(why);
        var moving = ReadinessMoving();
        var shells = _sessionManagers.Values.Count(sm => !sm.IsElsewhere);
        return new Shutdown.LiveUpgradeReadiness(true, null, moving, shells) { NotSaved = NotSavedForUpgrade() };
    }

    private HashSet<string> ReadinessMoving()
    {
        var moving = _processHandler.HandoverCandidates().Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        // A pipes process the PTY host runs moves too, to a successor of this build (which adopts them).
        foreach (var p in _processHandler.PipeHandoverCandidates()) moving.Add(p.Id);
        return moving;
    }

    /// <summary>Why the terminals cannot be handed over, or null when they can.</summary>
    internal string? HandoverPreflight(IReadOnlyList<ManagedProcess> processes, IReadOnlyList<ManagedSession> sessions)
    {
        // One on another computer is held by a program of its own, which the successor attaches to as to the PTY host.
        foreach (var p in processes)
            if (p.Connection is Mosh.MoshPtyConnection)
                return "a Mosh terminal is open, and its key is only in this server's memory";
            else if (p.Connection is not HostPtyConnection { Client.IsClosed: false } && OfRemoteSession([p]))
                return "a terminal belongs to a remote PowerShell session";

        var connections = processes.Select(p => (Kind: "terminal", p.Id, p.Connection))
            .Concat(sessions.Select(s => (Kind: "session", s.Id, s.Connection))).ToList();
        if (UsesHostWire(processes, sessions)) return null;
        // Those in a host are attached to there. The others move by their descriptors, which only Linux passes on.
        var outside = connections.Where(c => !IsHosted(c.Connection)).ToList();
        if (!OperatingSystem.IsLinux())
        {
            var first = outside[0];
            return $"{first.Kind} {Short(first.Id)} was started outside the PTY host (BEAGLE_PTY_HOST), so it cannot outlive this session server";
        }
        var (own, error) = OpenPidfd(Environment.ProcessId);
        if (own < 0)
            return error is UnixHandles.EMfile or UnixHandles.ENfile or UnixHandles.ENoMem
                ? NoHandleException.Words(error) : "this kernel has no pidfd (Linux 5.3+ is needed)";
        UnixHandles.close(own);
        if (!PortaPoller.IsBound) return "this build cannot bind the PTY poller";
        foreach (var c in outside)
            if (!CanHandOver(c.Connection)) return $"{c.Kind} {Short(c.Id)} cannot be read without blocking";
        return null;

        static string Short(string id) => id[..Math.Min(8, id.Length)];
    }

    /// <summary>Whether one of them belongs to a session on another computer (PowerShell remoting, Mosh), connected or waiting, rebuilt here or not yet.</summary>
    private bool OfRemoteSession(IReadOnlyCollection<ManagedProcess> processes) =>
        // The terminal itself says so too: its session may not have been handed to this server (ManagersToRebuild).
        processes.Any(OnAnotherComputer) || ManagersToHand(processes.Select(p => p.Model.SessionManagerId).Distinct(StringComparer.Ordinal))
            .Any(m => BeagleTerm.Sessions.ConnectionKinds.IsOnAnotherComputer(m.ConnectionKind));

    /// <summary>
    /// Whether this handover goes over a pipe (a manifest of host sessions only, any OS) rather than over the socket
    /// that can carry descriptors beside them (Linux): when every terminal is in a host, or off Linux, where nothing else can move.
    /// </summary>
    private static bool UsesHostWire(IReadOnlyList<ManagedProcess> processes, IReadOnlyList<ManagedSession> sessions)
    {
        var all = processes.Select(p => p.Connection).Concat(sessions.Select(s => s.Connection)).ToList();
        if (all.Count == 0) return !OperatingSystem.IsLinux();
        return all.All(IsHosted);
    }

    /// <summary>Whether it lives in a program that goes on without this server: the PTY host, or a holder of remote terminals.</summary>
    private static bool IsHosted(Porta.Pty.IPtyConnection connection) => connection is HostPtyConnection { Client.IsClosed: false };

    [SupportedOSPlatform("linux")]
    private static bool CanHandOver(Porta.Pty.IPtyConnection connection) =>
        connection.SupportsCancellableRead && (connection is AdoptedPtyConnection || PortaDescriptor.Of(connection) is not null);

    /// <summary>
    /// Whether every holder of the remote terminals that move answers: asked while everything runs. Found out at the freeze, or by
    /// the successor, a silent one would cost all other terminals a pause.
    /// </summary>
    private static async Task<bool> HoldersAnswerAsync(IReadOnlyList<ManagedProcess> processes, CancellationToken ct)
    {
        var answers = await Task.WhenAll(processes.Where(OnAnotherComputer).Select(p => ((HostPtyConnection)p.Connection).Client).Distinct()
            .Select(AnswersAsync)).ConfigureAwait(false);
        return answers.All(a => a);

        async Task<bool> AnswersAsync(PtyHostClient holder)
        {
            try
            {
                await holder.ListAsync(ct).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException or PtyHostRequestException or OperationCanceledException)
            {
                ServerLog.Log($"live-upgrade: a holder of remote terminals does not answer: {ex.GetType().Name}");
                return false;
            }
        }
    }

    private async Task<UpgradeOutcome> UpgradeCoreAsync(Func<string, int> startAdopter, CancellationToken ct)
    {
        var processes = _processHandler.HandoverCandidates();
        var sessions = _sessionHandler.HandoverCandidates();
        if (HandoverPreflight(processes, sessions) is { } why) return new UpgradeOutcome(false, StageOf(why), why);
        if (!await HoldersAnswerAsync(processes, ct).ConfigureAwait(false))
            return new UpgradeOutcome(false, "preflight", "the program that keeps the terminals on another computer does not answer");

        var hostWire = UsesHostWire(processes, sessions);
        var format = hostWire ? HandoverManifest.HostFormat : HandoverManifest.Format;
        string? socketPath = null;
        Socket? listener = null;
        System.IO.Pipes.NamedPipeServerStream? pipeServer = null;
        IHandoverWire? channel = null;
        var frozen = new List<Func<Task>>();
        var temporaryFds = new List<int>();
        Stopwatch? frozenFor = null, closedFor = null;
        Func<Task<UpgradeOutcome>>? endForStop = null;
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

            // While everything runs and nobody waits: what this upgrade ends has its screen on disk. Saved again below, in the short time
            // there is then, is only what printed since.
            await SaveBeforeUpdateAsync(ReadinessMoving(), ct).ConfigureAwait(false);

            int adopterPid;
            try { adopterPid = startAdopter(adoptArg); }
            catch (Exception ex)
            {
                ServerLog.Log($"live-upgrade: the successor did not start: {ex.GetType().Name}: {ex.Message}");
                return new UpgradeOutcome(false, "start", "the new session server did not start");
            }
            var adopterStarted = adopterPid > 0 ? BeagleTerm.Utilities.LocalServerDiscovery.ProcessStartTicks(adopterPid) : null;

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
            // An adopter that claims agent slots handed in place says so; an older one books them again itself.
            var adopterClaimsSlots = hello["slots"] is System.Text.Json.Nodes.JsonValue slotsNode
                && slotsNode.TryGetValue<string>(out var slotsMode) && slotsMode == HandoverManifest.SlotTransfer;
            if (!formats.Contains(format))
            {
                await channel.SendAsync("fail", new { reason = $"the donor writes format {format}" }, step.Token).ConfigureAwait(false);
                return new UpgradeOutcome(false, "format", "the new session server cannot read this one's handover format");
            }
            var features = hello["features"]?.AsArray().Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];

            // From here no request changes what is described below: what is under way is finished, what arrives waits for
            // whoever serves next. Before the freeze, so a slow request costs the terminals nothing.
            var closing = Stopwatch.StartNew();
            if (await _handoverGate.CloseAsync(RequestDrainTimeoutForTests ?? RequestDrainTimeout).ConfigureAwait(false) is { Count: > 0 } busy)
            {
                ServerLog.Log($"live-upgrade: still under way after {RequestDrainTimeout.TotalSeconds:0}s: {string.Join(", ", busy)}");
                return new UpgradeOutcome(false, RequestsStage, "a request to this session server did not finish in time");
            }
            // Nobody asks for what the backlog does, so no gate holds it: a start after the file is read here would be lost, or
            // made twice.
            var drainLeft = (RequestDrainTimeoutForTests ?? RequestDrainTimeout) - closing.Elapsed;
            if (await FreezeBacklogAsync(drainLeft > TimeSpan.Zero ? drainLeft : TimeSpan.Zero).ConfigureAwait(false) is { } stage)
            {
                var problem = stage == SaveStage ? _backlogHandler.Service.Store.SaveError ?? BacklogNotSaved : "the backlog was still starting or ending an item";
                ServerLog.Log($"live-upgrade: {problem}");
                return new UpgradeOutcome(false, stage, problem);
            }
            // Here, while the terminals still run: a file known to be behind costs them no pause.
            foreach (var participant in HandoverParticipants())
                if (participant.NotSaved(TimeSpan.FromSeconds(1)) is { } behind)
                {
                    ServerLog.Log($"live-upgrade: {behind}");
                    return new UpgradeOutcome(false, SaveStage, behind);
                }
            if (_processHandler.Ledger?.NotSaved() is { } unrecorded)
            {
                ServerLog.Log($"live-upgrade: {unrecorded}");
                return new UpgradeOutcome(false, SaveStage, unrecorded);
            }
            closedFor = closing;
            if (WhileRequestsWaitForTests is { } meanwhile) await meanwhile().ConfigureAwait(false);
            // A terminal started while the successor did moves too.
            processes = _processHandler.HandoverCandidates();
            sessions = _sessionHandler.HandoverCandidates();
            if (HandoverPreflight(processes, sessions) is { } changed) return new UpgradeOutcome(false, StageOf(changed), changed);
            if (!features.Contains(HandoverManifest.FeatureRemoteManagers) && (OfRemoteSession(processes) || !NothingLeft))
                return new UpgradeOutcome(false, "format", "the new session server is an older version that cannot keep a session on another computer");
            if (hostWire && !UsesHostWire(processes, sessions)) return new UpgradeOutcome(false, "preflight", "the terminals changed while the new session server started");
            if (!hostWire && !features.Contains(HandoverManifest.FeatureMixedTerminals)
                && processes.Select(p => p.Connection).Concat(sessions.Select(s => s.Connection)).Any(IsHosted))
                return new UpgradeOutcome(false, "format", "the new session server is an older version that cannot take terminals inside and outside the PTY host together");

            // Pipes processes in the PTY host go only to a successor that says it adopts them; otherwise they stay
            // ledger records, as before (an older one would take them for terminals, or leave them held by nobody).
            IReadOnlyList<ManagedProcess> pipes = features.Contains(HandoverManifest.FeaturePipes) ? _processHandler.PipeHandoverCandidates() : [];

            if (!await _handoverGate.DescribingAsync(LetGoTimeout).ConfigureAwait(false))
                ServerLog.Log($"live-upgrade: a key was still being written after {LetGoTimeout.TotalSeconds:0}s; whether it was typed is handed over as unknown");
            // Freeze: after this nothing reads the terminals until the adopter does (or a thaw).
            frozenFor = Stopwatch.StartNew();
            var freezes = processes.Select(async p => (Ok: await p.FreezeAsync(FreezeTimeout).ConfigureAwait(false), Thaw: (Func<Task>)p.ThawAsync))
                .Concat(sessions.Select(async s => (Ok: await s.FreezeAsync(FreezeTimeout).ConfigureAwait(false), Thaw: (Func<Task>)s.ThawAsync)))
                .Concat(pipes.Select(async p => (Ok: await p.FreezeAsync(FreezeTimeout).ConfigureAwait(false), Thaw: (Func<Task>)p.ThawAsync)));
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
                    Screen = s.SnapshotForHandover(), ExitCode = s.ExitCodeToHand(nobodyToAsk: host is null && pidfd < 0), Host = host, WindowHeld = s.IsWindowHeld,
                    Created = s.StartUnknown ? null : s.Created,
                });
            }
            var handedPipes = new List<HandedProcess>();
            foreach (var p in pipes)
            {
                var h = (HostPtyConnection)p.Connection;
                // Frozen: Consumed is exactly the bytes the ring (and the turn reader) has seen.
                handedPipes.Add(_processHandler.DescribeForHandover(p, -1, -1, screen: null,
                    new HostTerminal(h.PipeName, h.Session, h.Consumed)) with { PipeState = p.DescribePipeState() });
                managerIds.Add(p.Model.SessionManagerId);
            }
            if (!LiveUpgradeFaults.Is("donor-without-managers")) // an older donor's manifest, for the tests
                manifest.Managers.AddRange(ManagersToHand(managerIds));
            // What the moving programs have up beside their terminals, and the user's acts queued on it: a caller that
            // polls again on the successor finds its question there, and the window can still answer it.
            var moved = manifest.Processes.Concat(handedPipes).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var surfaces = moved.Select(_surfaceHandler.Store.ExportOwner).OfType<HandedSurfaceOwner>().ToList();
            manifest = manifest with
            {
                FdCount = fds.Count,
                Pipes = handedPipes.Count > 0 ? handedPipes : null,
                Surfaces = surfaces.Count > 0 ? surfaces : null,
                SurfaceWindow = _surfaceHandler.Store.HasWindow,
                AnswersOnDisk = true,
                StatusItems = _statusHandler.Store.ExportPushed(moved) is { Count: > 0 } statusItems ? statusItems : null,
                UiActions = _uiActionHandler.Store.ExportTerminal(moved) is { Count: > 0 } uiActions ? uiActions : null,
                Starts = _processHandler.TileStarts.Export() is { Count: > 0 } starts ? starts : null,
                Leftovers = _leftovers?.Export(),
            };

            await channel.SendAsync("manifest", manifest, step.Token).ConfigureAwait(false);
            if (fds.Count > 0 && OperatingSystem.IsLinux() && channel is HandoverChannel withFds) withFds.SendFds(fds);
            if (OperatingSystem.IsLinux()) foreach (var fd in temporaryFds) UnixHandles.close(fd);
            temporaryFds.Clear();
            await channel.ExpectAsync("ready", step.Token).ConfigureAwait(false);
            if (LiveUpgradeFaults.Is("donor-after-ready")) throw new IOException("injected: donor failure after ready");
            // The last moment at which calling it off costs nothing.
            if (!_backlogHandler.Service.Store.Flush()) return new UpgradeOutcome(false, SaveStage, BacklogNotSaved);

            // Before the successor reads the mailboxes: mail taken after that would be saved where nobody looks.
            _follow.Freeze();
            _noticeHandler.Store.StopAlarm();
            _messageHandler.Mailboxes.Freeze();

            // ── The endpoint goes to the successor. The terminals stay ours until it serves. ──
            await NotifyAllBoundedAsync(_clients.Values.ToArray(), JsonRpcProtocol.SerializeNotification("server.upgrading", new
            {
                instanceId = InstanceId,
                successorPid = adopterPid > 0 ? adopterPid : (int?)null,
                moved = moved.Count + manifest.Sessions.Count,
            }), ShutdownNotifyBound).ConfigureAwait(false);
            async Task<UpgradeOutcome> LetGoAsync(int? pid, string? instance, bool unsure = false)
            {
                // The successor holds every terminal now, and no stop of this server ends them any more.
                lock (_endMarks)
                {
                    if (_handoverStep is HandoverStep.CalledOff && !unsure) throw new OperationCanceledException(Stopping);
                    _handoverStep = HandoverStep.LetGo;
                    HandedOver = true;
                }
                // Their agent slots move to the successor first, so the booking never leaves the queue; what does not
                // move is given back as each terminal is let go.
                if (adopterClaimsSlots && pid is { } successor) await _processHandler.HandSlotsToAsync(manifest.Processes.Concat(handedPipes), successor).ConfigureAwait(false);
                // Typed on a connection to this daemon: it is written first, or goes to the successor.
                var letGoBound = LetGoTimeoutForTests ?? LetGoTimeout;
#if STATEWALK_SEAMS
                StatewalkSeams.At("upgrade.serving-heard");
#endif
                if (!await _handoverGate.LetGoAsync(letGoBound).ConfigureAwait(false))
                    ServerLog.Log($"live-upgrade: a request for a terminal did not finish within {letGoBound.TotalSeconds:0}s");
#if STATEWALK_SEAMS
                StatewalkSeams.At("upgrade.forgetting");
#endif
                // Unsure, the records stay: the successor drops them when it serves (Adopted), and should it never, they bring the work back.
                if (!unsure) _processHandler.Ledger?.HandedOn();
                // Let go of them without a signal.
                _backlogHandler.Service.Store.LetGo();
                foreach (var participant in HandoverParticipants()) participant.OnProcessesHandedOver(processes.Concat(pipes).Select(p => p.Id));
                foreach (var p in processes) _processHandler.ForgetHandedOver(p);
                foreach (var p in pipes) _processHandler.ForgetHandedOver(p);
                foreach (var s in sessions) _sessionHandler.ForgetHandedOver(s);
                frozen.Clear();
                ServerLog.Log($"live-upgrade: handed {processes.Count} terminal(s), {sessions.Count} session(s) and {pipes.Count} pipes process(es) to pid {pid} ({instance})");
                return new UpgradeOutcome(true, Pid: pid, InstanceId: instance, Moved: processes.Count + sessions.Count + pipes.Count);
            }

            string? notSaved = null;
            var toldReleased = false;
            // Ended before this server takes its terminals down, or it would take over ones that are dying and drop their records.
            endForStop = async () =>
            {
                if (!toldReleased || !AdopterLives(adopterPid) || EndAdopter(adopterPid, adopterStarted)) return new UpgradeOutcome(false, StoppingStage, Stopping);
                ServerLog.Log($"live-upgrade: the successor (pid {adopterPid}) could not be ended, and may serve; the terminals are left to it");
                return await LetGoAsync(adopterPid > 0 ? adopterPid : null, null, unsure: true).ConfigureAwait(false);
            };
            try
            {
                // In here from the first step that has to be undone: whatever fails, the endpoint is taken back.
                await ReleaseEndpointAsync().ConfigureAwait(false);
#if STATEWALK_SEAMS
                StatewalkSeams.At("upgrade.path-freed");
#endif
                SaveState(handingOver: true);
                // The successor reads the smart cd's record next, and writes it from then on.
                if (SmartCd.SmartCdEngine.Current is { } smartCd && !smartCd.Store.Freeze(TimeSpan.FromSeconds(1)))
                    ServerLog.Log("live-upgrade: a save of the smart cd record is stuck (slow disk?); it is given up");
                // What does not move (runspaces, pipes processes, agent chats) is cut off: the ledger brings it back.
                // Not once this server ends: what a stop recorded of the moving terminals would go, and they end with it.
                lock (_endMarks)
                {
                    if (IsEnding) throw new OperationCanceledException(Stopping);
                    notSaved = _shutdown.RecordForHandover(moved);
                }
                // What this upgrade ends would be gone without a trace: it does not go on, and is tried again later (RefusedOverSave).
                if (LiveUpgradeFaults.Is("donor-record-not-saved")) notSaved = Shutdown.ShutdownLedger.NotSavedWords;
                if (notSaved is not null) throw new IOException(notSaved);
                KeepWhatIsCutOff(moved);

                // The successor reads the file next and writes it from here on, unless this fails.
                notSaved = BacklogNotSaved;
                if (LiveUpgradeFaults.Is("donor-backlog-not-saved") || !_backlogHandler.Service.Store.HoldWrites()) throw new IOException(notSaved);
                foreach (var participant in HandoverParticipants())
                {
                    notSaved = "a file could not be saved"; // what is said of one that throws
                    if (LiveUpgradeFaults.Is("donor-file-not-saved")) throw new IOException(notSaved);
                    notSaved = participant.HoldWrites();
                    if (notSaved is not null) throw new IOException(notSaved);
                }
                notSaved = null;
                lock (_endMarks)
                {
                    if (IsEnding || _handoverStep is not HandoverStep.Preparing) throw new OperationCanceledException(Stopping);
                    _handoverStep = HandoverStep.Told;
                }
                toldReleased = true; // before the send: one that fails may still have arrived
                await channel.SendAsync("released", null, step.Token).ConfigureAwait(false);
                using var serve = CancellationTokenSource.CreateLinkedTokenSource(ct);
                serve.CancelAfter(AdopterServingTimeout);
                var serving = await channel.ExpectAsync("serving", serve.Token).ConfigureAwait(false);
                return await LetGoAsync(serving["pid"]?.GetValue<int>(), serving["instanceId"]?.GetValue<string>()).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCalledOff)
            {
                // The successor did not say it serves. Until proven otherwise everything is still ours:
                // our copies of every master and pidfd were never closed, so even a successor that died
                // holding them ended nothing. Take the endpoint back.
                ServerLog.Log($"live-upgrade: no 'serving' from the successor ({ex.GetType().Name}: {ex.Message}); reclaiming");
                // It takes the terminals over only once it was told the path is free.
                var gaveUp = ex is HandoverRefusedException || !toldReleased;
                var trying = System.Diagnostics.Stopwatch.StartNew();
                while (!await ReclaimEndpointAsync().ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested(); // a stop: endForStop
                    // The socket is held by a live daemon. The successor, when only its last message was lost: thawing now
                    // would read every terminal twice; it has them. Or one a window started while the path was free.
                    var successor = await SuccessorServesAsync(adopterPid, adopterStarted, gaveUp, ct).ConfigureAwait(false);
                    if (successor is SuccessorAnswer.Serves)
                    {
                        ServerLog.Log("live-upgrade: the successor holds the endpoint; treating the handover as complete");
                        return await LetGoAsync(adopterPid > 0 ? adopterPid : null, null).ConfigureAwait(false);
                    }
                    if (successor is SuccessorAnswer.Ended)
                    {
                        // Its answer took all the time there was. The path it leaves is taken now, not at the next check: a window
                        // that connects before that starts a server of its own there.
                        gaveUp = true;
                        trying.Restart();
                        continue;
                    }
                    if (successor is SuccessorAnswer.Silent)
                    {
                        // The path is another's once somebody answers there (CheckEndpointAsync). Given up for one that then failed
                        // to start, it left these terminals out of reach of every new window.
                        ServerLog.Log($"live-upgrade: somebody holds {_socketPath} and says nothing; going on without it and trying again");
                        _endpointLost = true;
                        break;
                    }
                    if (successor is not SuccessorAnswer.IsAnother)
                    {
                        if (trying.Elapsed <= SuccessorAnswerTimeout) continue;
                        // Nobody serves the path and it cannot be bound: its lock is held, or cannot be opened. The terminals
                        // are paused all this time, so the path is tried again later (CheckEndpointAsync).
                        ServerLog.Log($"live-upgrade: {_socketPath} cannot be bound again yet; going on without it and trying again");
                        _endpointLost = true;
                        break;
                    }
                    EndSuccessor();
                    PathTakenDuringHandover();
                    return new UpgradeOutcome(false, "serving", "another session server took this one's place while the new one started; this one keeps its terminals");
                }
                // Nor one that ends: the path it leaves is free again while its terminals are taken down.
                if (_endpointLost || IsEnding) EndSuccessor();
                if (notSaved is not null) return new UpgradeOutcome(false, SaveStage, notSaved);
                return new UpgradeOutcome(false, "serving", "the new session server did not start serving; this one carries on");

                // Without the path this server cannot keep a successor that still runs from binding it later and taking over
                // terminals that are read here again.
                void EndSuccessor()
                {
                    if (!gaveUp && AdopterLives(adopterPid) && !EndAdopter(adopterPid, adopterStarted))
                        ServerLog.Log($"live-upgrade: the successor (pid {adopterPid}) may still run; it could not be ended");
                }
            }
        }
        catch (Exception) when (endForStop is not null && IsCalledOff)
        {
            return await endForStop().ConfigureAwait(false);
        }
        catch (NoHandleException ex)
        {
            ServerLog.Log($"live-upgrade: called off: {ex.Message}");
            return new UpgradeOutcome(false, HandlesStage, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"live-upgrade: handover failed: {ex.GetType().Name}: {ex.Message}");
            var stage = ex is HandoverRefusedException ? "refused" : ex is OperationCanceledException ? "timeout" : "exchange";
            return new UpgradeOutcome(false, stage, ex is HandoverRefusedException ? ex.Message : "the handover did not complete; this session server carries on");
        }
        finally
        {
            // Who serves is decided. Last thing here, and whatever the rest of it does: no request waits for ever.
            using var decided = new DecideRequests(this);
            // Not handed over: the mail is still ours, with whatever the successor did to it before it gave up.
            if (!HandedOver)
            {
                // What only the hand-over cut off is not, after all. Not sooner: a successor whose last message was lost serves.
                _processHandler.Ledger?.HandoverFailed();
                SmartCd.SmartCdEngine.Current?.Store.Thaw();
                // A stop that began meanwhile keeps the mail and the resume records of what it takes down: not undone here.
                lock (_endMarks)
                {
                    if (!_goingDown && Volatile.Read(ref _disposed) == 0)
                    {
                        _messageHandler.Mailboxes.Thaw();
                        _follow.Thaw();
                        _noticeHandler.Store.ResumeAlarm();
                        // A program that ends from here on ended by itself: its resume record goes.
                        if (_transcripts is { } records) records.DaemonStopping = false;
                    }
                }
            }
            if (OperatingSystem.IsLinux()) foreach (var fd in temporaryFds) UnixHandles.close(fd);
            foreach (var thaw in frozen)
            {
                try { await thaw().ConfigureAwait(false); }
                catch (Exception ex) { ServerLog.Log($"live-upgrade: a thaw failed: {ex.GetType().Name}"); }
            }
            // After the terminals: it reads a file, and they should not wait for that.
            if (!HandedOver)
            {
                // Displaced meanwhile: the file is the other server's.
                foreach (var participant in _displaced ? [] : HandoverParticipants())
                {
                    try { participant.ResumeWrites(); }
                    catch (Exception ex) { ServerLog.Log($"live-upgrade: {participant.GetType().Name} did not resume: {ex.GetType().Name}: {ex.Message}"); }
                }
                try { ResumeBacklog(); }
                catch (Exception ex) { ServerLog.Log($"live-upgrade: the backlog did not resume: {ex.GetType().Name}: {ex.Message}"); }
            }
            // Until the successor said it serves, which is a little after it started reading them; or until the thaw.
            if (frozenFor is not null) ServerLog.Log($"live-upgrade: terminals paused for {frozenFor.ElapsedMilliseconds} ms");
            if (closedFor is not null) ServerLog.Log($"live-upgrade: {_handoverGate.HeldSinceClose} requests held, over {closedFor.ElapsedMilliseconds} ms");
            channel?.Dispose();
            pipeServer?.Dispose();
            listener?.Dispose();
            if (socketPath is not null) try { File.Delete(socketPath); } catch { /* best effort */ }
        }
    }

    /// <summary>Lets the requests that waited go on: to the successor when it has the terminals, else here.</summary>
    private readonly struct DecideRequests(SessionServer server) : IDisposable
    {
        public void Dispose()
        {
            if (server.HandedOver) server._handoverGate.PassOn();
            else server._handoverGate.Reopen();
        }
    }

    /// <summary>
    /// Adds a terminal's master and pidfd to the descriptor list and returns their indexes. A pidfd for
    /// a child this daemon spawned is opened now, while it is still the parent (so the pid is the child's);
    /// one that already exited gets -1. An adopted terminal passes on the pidfd it was given.
    /// Only "no such process" says that it exited, or EINVAL where an older kernel still has the pid as that of a group. Any other
    /// failure (too many open files) says nothing of the program: it may run, and the successor would report it as ended. So that
    /// calls the upgrade off.
    /// </summary>
    /// <exception cref="NoHandleException">The program may run and has no pidfd.</exception>
    [SupportedOSPlatform("linux")]
    private (int Master, int Pidfd) HandleIndexes(Porta.Pty.IPtyConnection connection, List<int> fds, List<int> temporary)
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
            pidfd = connection.HasExited ? -1 : Open(connection.Pid);
            if (pidfd >= 0) temporary.Add(pidfd);
        }
        fds.Add(raw);
        var master = fds.Count - 1;
        if (pidfd < 0) return (master, -1);
        fds.Add(pidfd);
        return (master, fds.Count - 1);

        int Open(int pid)
        {
            var (fd, error) = OpenPidfd(pid);
            return fd >= 0 || error is UnixHandles.ESrch or UnixHandles.EInval ? fd : throw new NoHandleException(error);
        }
    }

    [SupportedOSPlatform("linux")]
    private (int Fd, int Error) OpenPidfd(int pid)
    {
        if (OpenPidfdForTests is { } open) return open(pid);
        var fd = UnixHandles.PidfdOpen(pid);
        return (fd, fd < 0 ? UnixHandles.LastError : 0);
    }

    /// <summary>The stage of a refusal by <see cref="HandoverPreflight"/>: a shortage may pass, the rest does not.</summary>
    private static string StageOf(string why) => why is NoHandleException.TooManyFiles or NoHandleException.TooLittleMemory ? HandlesStage : "preflight";

    /// <summary>The system gave no handle for a program that may still run (<see cref="HandleIndexes"/>). The message is for the user.</summary>
    private sealed class NoHandleException(int error) : Exception(Words(error))
    {
        internal const string TooManyFiles = "too many files are open to hand the running programs over";
        internal const string TooLittleMemory = "there is too little memory to hand the running programs over";

        internal static string Words(int error) => error switch
        {
            UnixHandles.EMfile or UnixHandles.ENfile => TooManyFiles,
            UnixHandles.ENoMem => TooLittleMemory,
            _ => $"the system gave no handle for a running program (error {error})",
        };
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
            _endpointLost = false;
            return true;
        }
        catch (SocketInUseException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // The terminals are still served to the clients already connected, and still ours; only new connections cannot
            // reach this daemon. Tried again every few seconds (CheckEndpointAsync).
            ServerLog.Log($"live-upgrade: re-binding the endpoint FAILED ({ex.GetType().Name}: {ex.Message}); trying again");
            try { await ReleaseEndpointAsync().ConfigureAwait(false); } catch (Exception) { } // half bound: nobody accepts there
            _endpointLost = true;
            return true;
        }
    }

    /// <summary>
    /// What was taken over and acts by itself goes on, once this server serves: the queues of chats, and lines that resume an agent,
    /// held by the last server.
    /// </summary>
    internal void GoOnWithWhatWasTakenOver()
    {
        _processHandler.ContinueQueuesTakenOver();
        _processHandler.StartHeldResumes();
    }

    /// <summary>Before this daemon starts: what it is handed is running, whatever the ledger says of it.</summary>
    internal void ExpectHandover(HandoverManifest manifest)
    {
        _processHandler.Ledger?.Expect(HandedIds(manifest));
        _adopted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Set while this daemon is to take terminals over (<see cref="ExpectHandover"/>), done once it has them all. It never ends when
    /// they could not be taken over: this daemon stops then, and the donor serves.
    /// </summary>
    private volatile TaskCompletionSource? _adopted;

    /// <summary>
    /// Holds a request until every handed terminal is registered. The path is bound before that, so a client can be here first: it was
    /// told that nothing runs, and <c>ai-usage service ensure</c> started a second watcher on that answer. <c>health</c> does not
    /// wait: the donor asks it who serves. False when the client left meanwhile: it asks again elsewhere, and doing both starts two.
    /// </summary>
    private async ValueTask<bool> WaitForAdoptionAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_adopted is not { Task.IsCompleted: false } adopted || request.Method is "auth" or "health") return true;
        await Task.WhenAny(adopted.Task, client.ReadLoopOver).WaitAsync(ct).ConfigureAwait(false);
        return !client.ReadLoopOver.IsCompleted;
    }

    /// <summary>Every handed terminal is registered: what waited for them is served.</summary>
    internal void HandoverAdopted() => _adopted?.TrySetResult();

    private static IReadOnlySet<string> HandedIds(HandoverManifest manifest) =>
        manifest.Processes.Concat(manifest.Pipes ?? []).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The adopter's last step, after this daemon has bound the socket: every handed terminal becomes
    /// a <see cref="ManagedProcess"/> / <see cref="ManagedSession"/> of this daemon over its adopted
    /// connection, seeded with the donor's screen, and starts reading. Session managers are rebuilt in
    /// the background once the donor has exited (see <see cref="RebuildManagersAsync"/>).
    /// </summary>
    internal void AdoptHandover(AdoptionPackage package)
    {
        var manifest = package.Manifest;
        if (AdoptsFromDonor && !_hasHandedTerminals)
        {
            _donorExit = LiveUpgradeAdopter.WaitForExitAsync(manifest.DonorPid, Timeout.InfiniteTimeSpan);
            _donorInstanceId = manifest.DonorInstanceId;
        }
        var byManager = new Dictionary<string, List<ManagedProcess>>(StringComparer.Ordinal);
        using var ticks = EnsureActivityPublisher().HoldTicks();
        // Every token before any output is read: one terminal may print another's.
        foreach (var handed in manifest.Processes.Concat(manifest.Pipes ?? [])) ProcessTokens.Restore(handed.Id, handed.Token, handed.QuestionToken);
        // Before any terminal is adopted: one that exits as soon as it is read takes its items and actions with it (ProcessGone).
        var handedIds = HandedIds(manifest);
        if (manifest.StatusItems is { } statusItems) _statusHandler.Store.ImportPushed(statusItems, handedIds);
        if (manifest.UiActions is { } uiActions) _uiActionHandler.Store.ImportTerminal(uiActions, handedIds);
        for (var index = 0; index < manifest.Processes.Count; index++)
        {
            var handed = manifest.Processes[index];
            var connection = package.ProcessConnection(index);
            var model = new ProcessModel
            {
                Id = handed.Id,
                SessionManagerId = handed.SessionManagerId,
                Pid = handed.Pid > 0 ? handed.Pid : null, // none here for a program on another computer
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
                Rerun = handed.Rerun,
                EndsWithParent = handed.EndsWithParent,
                RelaunchSpec = handed.RelaunchSpec,
                RelaunchAttempt = handed.RelaunchAttempt,
                PriorOperationIds = handed.PriorOperationIds ?? [],
            };
            managed.SeedScreen(handed.Screen);
            if (package.Replays is { } replays) managed.SeedReplay(replays[index]);
            // The seeded screen is the stream up to here: a crash note written before the next output must say so.
            if (connection is HostPtyConnection hosted)
            {
                managed.Pump.StreamResumesAt(hosted.Consumed);
                // What was replayed onto it is stored again. The host counts from where this server attached. With a whole ring
                // replayed it has no room for what it reads next, and this server would hear nothing to acknowledge.
                hosted.Stored();
            }
            // After the screen: a snapshot can carry a reset, which clears what the program said.
            managed.RestoreProgramState(handed.Program);
            if (handed.CellWidth is { } w && handed.CellHeight is { } h) managed.RestoreCellSize(new CellPixelSize(w, h));
            managed.RestoreActivity(handed.Activity, DateTime.UtcNow);
            managed.TypedKeys.Restore(handed.TypedKeys);
            _processHandler.AdoptHandedOver(managed, handed);
            if (!byManager.TryGetValue(handed.SessionManagerId, out var list)) byManager[handed.SessionManagerId] = list = [];
            list.Add(managed);
        }
        var handedPipes = manifest.Pipes ?? [];
        for (var index = 0; index < handedPipes.Count; index++)
        {
            var handed = handedPipes[index];
            var managed = new ManagedProcess(ModelOf(handed), package.PipeConnection(index), _processHandler.OnProcessExited, hasScreen: false)
            {
                LaunchCwd = handed.LaunchCwd,
                RunOnce = handed.RunOnce,
                Rerun = handed.Rerun,
                EndsWithParent = handed.EndsWithParent,
                RelaunchSpec = handed.RelaunchSpec,
                RelaunchAttempt = handed.RelaunchAttempt,
                PriorOperationIds = handed.PriorOperationIds ?? [],
            };
            if (handed.PipeState is { } state) managed.RestorePipeState(state, _transcripts, ClaudeResumeFor(handed.Id, state));
            // The restored state is the stream up to here: a crash note written before the next output must say so.
            if (package.PipeConnection(index) is HostPtyConnection hosted) managed.Pump.StreamResumesAt(hosted.Consumed);
            managed.RestoreProgramState(handed.Program);
            managed.RestoreActivity(handed.Activity, DateTime.UtcNow);
            managed.TypedKeys.Restore(handed.TypedKeys);
            _processHandler.AdoptHandedOver(managed, handed);
            if (!byManager.TryGetValue(handed.SessionManagerId, out var list)) byManager[handed.SessionManagerId] = list = [];
            list.Add(managed);
        }
        // The donor went on recording after this daemon read the file: its answered questions are answered here too.
        _noticeHandler.Store.Reload();
        _projectWorkHandler.Host.Sightings.Reload();
        if (!manifest.AnswersOnDisk)
            _surfaceHandler.Store.ForgetSaved(manifest.Processes.Concat(manifest.Pipes ?? []).Select(p => p.Id));
        if (manifest.SurfaceWindow) _surfaceHandler.Store.ExpectWindow();
        foreach (var owner in manifest.Surfaces ?? []) _surfaceHandler.Store.ImportOwner(owner);
        _processHandler.TileStarts.Import(manifest.Starts);
        _processHandler.TileStarts.Load();
        // From a donor that kept no such record: the first terminal of each session, which for a tile's own session is the tile.
        foreach (var p in manifest.Processes.OrderBy(p => p.StartedAt))
            _processHandler.TileStarts.Unnamed(SessionManagerRegistry.SessionKeyOf(manifest.Managers.Find(m => m.Id == p.SessionManagerId)?.IndexKey),
                p.Id, TileStarts.DigestOf(p.Command, p.Args));
        _messageHandler.OnProcessesAdopted();
        foreach (var participant in HandoverParticipants()) participant.OnProcessesAdopted(manifest.Processes.Concat(manifest.Pipes ?? []).Select(p => p.Id));
        // Before any of them can be taken for ended: whether a question outlives its terminal hangs on it. Read from the disk only
        // for a terminal whose conversation is not known, so at most once for each terminal at a takeover.
        _follow.OnProcessesAdopted(manifest.Processes.Select(p => p.Id),
            id => _transcripts is { } records ? ProgramResumeStore.LoadAsync(records, id, CancellationToken.None).GetAwaiter().GetResult() : null);
        for (var index = 0; index < manifest.Sessions.Count; index++)
        {
            var handed = manifest.Sessions[index];
            var session = new ManagedSession(handed.Id, handed.Name, handed.Command, handed.Cwd,
                package.SessionConnection(index), Math.Max(1, handed.Cols), Math.Max(1, handed.Rows))
            {
                Created = handed.Created ?? DateTime.UtcNow,
                StartUnknown = handed.Created is null,
            };
            session.SeedScreen(handed.Screen);
            if (handed.WindowHeld) session.KeepForWindow();
            if (!_sessionHandler.AdoptHandedOver(session))
                ServerLog.Log($"live-upgrade: session {handed.Id} was already registered; the handed copy is not adopted");
        }
        if (manifest.Leftovers is { } leftovers) _leftovers?.Import(leftovers);
        // Not before every terminal is here: files of one that is missing would be cleared away (OldestProgram).
        _hasHandedTerminals = true;
        // The pass above may have run before that was said, and then did nothing.
        _ = _follow.Schedule();
        package.MarkAdopted();
        // One a crashed server left ended is here for its exit code and last screen only: the record that brings it back stays.
        _processHandler.Ledger?.Adopted(HandedIds(manifest).Where(id => !package.Ended.Contains(id)).ToHashSet(StringComparer.Ordinal));
        // Not before: a donor that missed this server's word asks for it and lets go of every terminal on the answer.
        PredecessorInstanceIds = LineageOf(manifest.DonorInstanceId, manifest.DonorLineage);
        _processHandler.BookAdoptedSlots(manifest.Processes.Concat(manifest.Pipes ?? []), manifest.DonorPid);
        // Nothing is posted here: the donor posted what the upgrade cut off, if anything, before it handed over. An
        // upgrade that cut nothing off says nothing; the window's host tag shows it (LiveUpgradePolicy).
        var managers = ManagersToRebuild(manifest.Managers, byManager.ToDictionary(
            e => e.Key, e => (IReadOnlyList<string?>)e.Value.Select(p => p.LaunchCwd).ToList(), StringComparer.Ordinal),
            byManager.Where(e => e.Value.Any(OnAnotherComputer)).Select(e => e.Key).ToHashSet(StringComparer.Ordinal));
        foreach (var m in managers)
        {
            _pendingManagers[m.Id] = m;
            if (!manifest.Managers.Any(h => h.Id == m.Id))
                ServerLog.Log($"live-upgrade: the donor did not hand session manager {Short(m.Id)}, which adopted terminals run under; rebuilding it without a session key");
        }
        _handedManagerIds = new HashSet<string>(managers.Select(m => m.Id), StringComparer.Ordinal);
        // On the pool, not on this thread: with no donor to wait for (a crash recovery, which runs before a client is
        // accepted) nothing in it is sure to yield before a PowerShell session is built. That is seconds on a cold server, and the
        // window gave up on servers that were only doing this, killed them and started others.
        _handoverRebuild = managers.Count == 0 ? Task.CompletedTask
            : Task.Run(() => RebuildManagersAsync(manifest.DonorPid, managers, byManager));
        // Last: until here this daemon can still give up, and the donor's backlog would go on.
        ResumeBacklog();
        // At once, by what the last server kept of their rest, and not at a later look: also of a terminal taken over late after a crash.
        _processHandler.LookAtThreads();
    }

    private static string Short(string id) => id[..Math.Min(8, id.Length)];

    private static ProcessModel ModelOf(HandedProcess handed) => new()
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

    /// <summary>
    /// A handed <c>/claude</c> chat's resume record, kept by this daemon from here on exactly as the spawn's was
    /// (<see cref="SessionManagerInstance"/>: synthesised from the CLI's init line, saved under the process id).
    /// </summary>
    private ProgramResumeTracker? ClaudeResumeFor(string processId, HandedPipeState state)
    {
        if (_transcripts is not { } store || !ResumePolicy.Allowed) return null;
        if (state.ClaudeArgv is not { Length: > 0 } argv || !ClaudeResumeArgv.IsClaude(argv[0])) return null;
        return HandedChatsResume(store, processId);
    }

    internal static ProgramResumeTracker HandedChatsResume(TranscriptStore store, string processId)
    {
        // The chat's next conversation (/clear) is on the account of the one it is in now.
        var now = ProgramResumeStore.LoadAsync(store, processId, CancellationToken.None).GetAwaiter().GetResult();
        var account = now is null ? null : ClaudeConversationAccount.OfAsync(store, now.Argv, CancellationToken.None).GetAwaiter().GetResult();
        return ProgramResumeTracker.SynthesisOnly(c =>
        {
            ProgramResumeStore.Save(store, processId, c);
            ClaudeConversationAccount.Keep(store, c, account);
        }, () => store.DaemonStopping);
    }

    /// <summary>
    /// The managers a handover carried that this daemon has not rebuilt yet, by id. A manager leaves it only once
    /// it is rebuilt; until then a further upgrade hands the record on (<see cref="ManagersToHand"/>). The rebuild
    /// waits for the donor to exit (up to 30s), so a second upgrade within that window used to find none of them
    /// in <c>_sessionManagers</c>, hand its successor a manifest with no managers, and drop the rebuild for good:
    /// every terminal then ran under a manager id no daemon knew, and the window refused its keystrokes.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HandedManager> _pendingManagers = new(StringComparer.Ordinal);

    /// <summary>Test seam: the rebuild waits for this as well as for the donor's exit (a donor that is slow to exit).</summary>
    internal Task? RebuildGateForTests { get; set; }

    /// <summary>
    /// What a donor hands on for the managers its handed terminals run under: one it is still waiting to rebuild
    /// goes as it was handed to this daemon (asked FIRST: a rebuild publishes the manager before it leaves the
    /// pending set, so this order can never miss one in between), one it holds goes as it is now.
    /// </summary>
    internal List<HandedManager> ManagersToHand(IEnumerable<string> managerIds)
    {
        var handed = new List<HandedManager>();
        foreach (var id in managerIds)
        {
            if (_pendingManagers.TryGetValue(id, out var pending)) handed.Add(pending);
            else if (_sessionManagers.TryGetValue(id, out var sm))
                handed.Add(new HandedManager(sm.Id, sm.IndexKey, sm.ConnectionKind.ToString(), sm.ConnectionUri, sm.Cwd,
                    WindowHeld: IsHeldByAWindow(sm.GuardedBy)));
        }
        return handed;
    }

    private bool IsHeldByAWindow(string? holder) => holder == OwnershipGuard.ReturningWindow
        || holder is not null && _clients.TryGetValue(holder, out var client) && client.IsLiveHolder && (client.IsWindow || client.IsReturningWindow);

    /// <summary>
    /// The managers an adopter rebuilds: every one the manifest carried, plus one for each manager id an adopted
    /// terminal names that the manifest did not carry (an older donor, or one that no longer held the manager).
    /// Such a manager is rebuilt under its id without a session key, in the first terminal's launch directory:
    /// <c>sm.reconcile</c> then knows it and lists its terminals, <c>sm.stop</c> finds them, and a window that names
    /// it (<c>sm.attach</c>) gets it back. Without it the id was unknown here while terminals ran under it.
    /// None for an id in <paramref name="elsewhere"/>, whose terminals run on another computer: a session of this one would take
    /// their commands. Those terminals are still listed, used and closed by their own id.
    /// </summary>
    internal static List<HandedManager> ManagersToRebuild(IReadOnlyList<HandedManager> handed,
        IReadOnlyDictionary<string, IReadOnlyList<string?>> launchCwdsByManager, IReadOnlySet<string>? elsewhere = null)
    {
        var managers = new List<HandedManager>(handed);
        var known = new HashSet<string>(handed.Select(m => m.Id), StringComparer.Ordinal);
        foreach (var (id, cwds) in launchCwdsByManager.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(id) || !known.Add(id)) continue;
            if (elsewhere?.Contains(id) == true)
            {
                ServerLog.Log($"live-upgrade: the donor did not hand session manager {Short(id)}, whose terminals run on another computer; it is not rebuilt");
                continue;
            }
            managers.Add(new HandedManager(id, IndexKey: null, nameof(ConnectionKind.Local), ConnectionUri: null,
                Cwd: cwds.FirstOrDefault(c => !string.IsNullOrEmpty(c))));
        }
        return managers;
    }

    private static bool OnAnotherComputer(ManagedProcess p) =>
        p.Connection is HostPtyConnection h && h.Client.Has(RemoteTerminals.RemoteTerminalSource.Feature);

    /// <summary>
    /// Rebuilds the session managers that owned the handed terminals — once the donor has exited (its
    /// transcripts are flushed and its managers' timelines no longer written), or after 30s. Stops once this
    /// daemon has handed its terminals on in turn: its successor rebuilds what is left (<see cref="ManagersToHand"/>).
    /// </summary>
    private async Task RebuildManagersAsync(int donorPid, IReadOnlyList<HandedManager> managers, Dictionary<string, List<ManagedProcess>> byManager)
    {
        await LiveUpgradeAdopter.WaitForExitAsync(donorPid, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        if (RebuildGateForTests is { } gate) await gate.ConfigureAwait(false);
        foreach (var handed in managers)
        {
            if (Volatile.Read(ref _disposed) == 1 || HandedOver) return;
            var processes = byManager.TryGetValue(handed.Id, out var list) ? list : [];
            try
            {
                if (await _smHandler.RebuildForHandoverAsync(handed, processes, CancellationToken.None).ConfigureAwait(false) is not null)
                    _pendingManagers.TryRemove(handed.Id, out _);
            }
            catch (Exception ex) { ServerLog.Log($"live-upgrade: rebuild of {Short(handed.Id)} failed: {ex.GetType().Name}"); }
        }
    }
}
