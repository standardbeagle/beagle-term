using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>pane.*</c>: what the fake <c>tmux</c> (<see cref="FakeTmuxEnvironment"/>) is answered from.
///
/// <para>
/// A pane is a terminal of this daemon; <see cref="PaneRegistry"/> gives each one its <c>%N</c>.
/// <c>pane.split</c> starts a new terminal in the session of the pane it splits and tells the
/// window holding that pane's window (<c>process.paneOpened</c>), which shows it as a tile beside
/// the leader. The new terminal has no holder until that window attaches, and its output buffers
/// in the ring meanwhile, like a spawn whose reply was lost. With no window attached it simply runs
/// headless — tmux's own contract — and <c>capture-pane</c> / <c>send-keys</c> still reach it.
/// </para>
/// <para>
/// Layout is the GUI's — a desktop's pane tree (desktop-panes.ts) — so the layout commands
/// (<c>select-layout</c>, <c>select-pane</c>, <c>resize-pane</c>, <c>swap-pane</c>, <c>join-pane</c>)
/// are validated here and relayed to the window holding the pane as <c>process.paneLayout</c>.
/// A tmux window is a desktop: <c>new-window</c> and <c>break-pane</c> make one in this daemon's
/// desktop store (<see cref="CreateWindowDesktop"/>) and tell the window that asked with ONE small
/// notice, <c>process.windowOpened</c>, which the general desktop-change broadcast is to replace.
/// </para>
/// <para>
/// Typing into a pane and reading its screen are not here: the shim uses <c>process.input</c> and
/// <c>process.preview</c>, which already do both.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private readonly PaneRegistry _panes = new();

    /// <summary>Test seam: the pane numbers this handler hands out.</summary>
    internal PaneRegistry Panes => _panes;

    internal const int MaxPaneTitleChars = 80;

    /// <summary>One terminal to start for a pane: what <see cref="SpawnPaneOverride"/> replaces in tests.</summary>
    internal sealed record PaneSpawn(string SessionManagerId, string Command, string[] Args, string? Cwd,
        int Cols, int Rows, string PaneId, IReadOnlyDictionary<string, string>? Env = null);

    /// <summary>Test seam: starts a pane's terminal without a session manager or a real PTY.</summary>
    internal Func<PaneSpawn, CancellationToken, Task<ManagedProcess>>? SpawnPaneOverride { get; set; }

    /// <summary>
    /// Makes a desktop for a new tmux window in this daemon's desktop store and returns its id, or
    /// null when it cannot (no store, the desktop limit). Wired by <see cref="SessionServer"/> to
    /// <see cref="DesktopRpcHandler.CreateForWindow"/>.
    /// </summary>
    internal Func<string, string?>? CreateWindowDesktop { get; set; }

    /// <summary>The desktop a daemon process is shown on, by this daemon's store (window names fall back to it).</summary>
    internal Func<IReadOnlyDictionary<string, (string Id, string Name)>>? DesktopsOfProcesses { get; set; }

    /// <summary>The layout operations <c>pane.layout</c> relays; anything else is refused.</summary>
    internal static readonly IReadOnlySet<string> LayoutOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "select-layout", "focus", "select-dir", "resize", "resize-to", "zoom", "swap",
    };

    /// <summary>tmux's layout names; others answer tmux's own "invalid layout".</summary>
    internal static readonly IReadOnlySet<string> LayoutNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "tiled", "even-horizontal", "even-vertical", "main-vertical", "main-horizontal",
    };

    private void RegisterPaneMethods()
    {
        Register("pane.split", RpcWork.NewWork, HandlePaneSplit);
        Register("pane.respawn", RpcWork.NewWork, HandlePaneRespawn);
        Register("pane.kill", RpcWork.Plumbing, HandlePaneKill);
        Register("pane.list", RpcWork.Plumbing, HandlePaneList);
        Register("pane.setTitle", RpcWork.Plumbing, HandlePaneSetTitle);
        Register("pane.newWindow", RpcWork.NewWork, HandlePaneNewWindow);
        Register("pane.break", RpcWork.Plumbing, HandlePaneBreak);
        Register("pane.join", RpcWork.Plumbing, HandlePaneJoin);
        Register("pane.layout", RpcWork.Plumbing, HandlePaneLayout);
        Register("pane.windows", RpcWork.Plumbing, HandlePaneWindows);
        Register("pane.renameWindow", RpcWork.Plumbing, HandlePaneRenameWindow);
    }

    private Task<ManagedProcess> SpawnPaneAsync(PaneSpawn spawn, CancellationToken ct)
    {
        if (SpawnPaneOverride is { } fake) return fake(spawn, ct);
        if (!_sessionManagers.TryGetValue(spawn.SessionManagerId, out var sm))
            throw new InvalidOperationException("The pane's session has ended");
        return sm.SpawnProcessAsync(spawn.Command, spawn.Args, spawn.Cols, spawn.Rows, OnProcessExited, ct,
            usePty: true, cwdOverride: spawn.Cwd, extraEnv: spawn.Env is { Count: > 0 } ? spawn.Env : null, tmuxPane: spawn.PaneId);
    }

    /// <summary>
    /// The shell a one-string command runs under, and what <c>show-options default-shell</c> answers.
    /// tmux runs a single command argument through its default shell, and the callers that rely on
    /// that write POSIX shell (<c>cd … &amp;&amp; env A=b claude …</c>), so on Windows it is Git's bash
    /// when there is one — never <c>System32\bash.exe</c>, which is WSL's and runs somewhere else.
    /// </summary>
    internal static string PosixShell()
    {
        if (!OperatingSystem.IsWindows()) return ShellResolver.GetDefaultShell();
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                 })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var bash = Path.Combine(root, "Git", "bin", "bash.exe");
            if (File.Exists(bash)) return bash;
        }
        return ShellResolver.GetDefaultShell();
    }

    /// <summary>
    /// A tmux command (split-window / respawn-pane's trailing arguments) as a program and its
    /// arguments. None: the user's shell. One: a shell command line, as tmux runs it. More: argv.
    /// </summary>
    internal static (string Command, string[] Args) PaneCommand(IReadOnlyList<string> argv, Func<string>? posixShell = null)
    {
        if (argv.Count == 0) return (ShellResolver.GetDefaultShell(), []);
        // A Windows shell is a name this daemon resolves, not a line for /bin/sh.
        if (argv.Count == 1 && WindowsShells.WindowsShellCommand.Is(argv[0])) return (argv[0], []);
        if (argv.Count == 1) return ((posixShell ?? PosixShell)(), ["-c", argv[0]]);
        var program = argv[0];
        // Callers fall back to /bin/sh when default-shell is not an absolute POSIX path, which no
        // Windows path is; that file does not exist there.
        if (OperatingSystem.IsWindows() && program is "/bin/sh" or "/bin/bash" or "/usr/bin/env")
            program = program == "/usr/bin/env" ? "env" : (posixShell ?? PosixShell)();
        return (program, argv.Skip(1).ToArray());
    }

    private static string[] StringArray(JsonRpcRequest request, string name) =>
        request.GetParam(name) is { ValueKind: JsonValueKind.Array } el
            ? el.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToArray()
            : [];

    private static string? ValidCwd(JsonRpcRequest request) =>
        request.GetStringParam("cwd") is { Length: > 0 } cwd && Path.IsPathRooted(cwd) && Directory.Exists(cwd) ? cwd : null;

    /// <summary>The live process a target names, or a refusal already written.</summary>
    private async Task<ManagedProcess?> ResolvePaneAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var target = request.GetStringParam("target");
        if (_panes.ResolveProcess(target) is { } pid && TryGetLiveProcess(pid, out var managed)) return managed;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't find pane",
            new { reason = "no-pane", target }, ct);
        return null;
    }

    /// <summary>
    /// The window to tell about a change to a pane group: whoever holds the leader, else whoever holds
    /// any other pane of it. A pane opened by split-window has no holder of its own until that window
    /// attaches it, which can be after the next command (respawn-pane follows split-window at once).
    /// </summary>
    private ServerClient? WindowHolder(int window)
    {
        // A window new-window just made has no holder until the GUI attaches its pane: the window it
        // was opened from speaks for it meanwhile (bounded: openers form no cycle, but never trust that).
        for (var hops = 0; hops < 8; hops++)
        {
            foreach (var (pid, _) in _panes.InWindow(window))
                if (TryGetOwnerClient(pid, out var owner)) return owner;
            if (_panes.OpenerOf(window) is not { } opener) return null;
            window = opener;
        }
        return null;
    }

    private void TellWindow(int window, string method, object payload)
    {
        if (WindowHolder(window) is not { } owner) return;
        _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification(method, payload), CancellationToken.None);
    }

    /// <summary>Starts a pane's terminal and indexes it under <paramref name="number"/>; reading starts unheld.</summary>
    private async Task<ManagedProcess> StartPaneAsync(ManagedProcess source, int number, string[] argv,
        string? cwd, CancellationToken ct, TemplateSpawn? templated = null)
    {
        // A template's program is argv already: it never goes through PaneCommand's one-string-is-a-shell-line rule.
        var (command, args) = templated is null ? PaneCommand(argv) : (templated.Expanded.Command, templated.Expanded.Args);
        var managed = await SpawnPaneAsync(new PaneSpawn(source.Model.SessionManagerId, command, args, cwd,
            source.Model.Cols > 0 ? source.Model.Cols : 80, source.Model.Rows > 0 ? source.Model.Rows : 24,
            PaneRegistry.PaneId(number), templated?.Expanded.Env), ct);
        if (templated is not null) SetInitialTags(managed.Id, [templated.Tag]);
        _processIndex.TryAdd(managed.Id, managed);
        WireIndexed(managed);
        _operations?.Begin("process", managed.Id, source.Model.SessionManagerId, command);
        return managed;
    }

    private object PaneWire(ManagedProcess managed, PaneRegistry.Pane pane, string? cwd) => new
    {
        processId = managed.Id,
        paneId = PaneRegistry.PaneId(pane.Number),
        windowId = PaneRegistry.WindowId(pane.Window),
        sessionManagerId = managed.Model.SessionManagerId,
        command = managed.Model.Command,
        args = managed.Model.Args,
        cwd,
        title = pane.Title,
    };

    /// <summary>
    /// The process the fake tmux runs in, for what it may END: the one its token proves
    /// (<see cref="CallerIdentity"/>). <c>caller</c> (its <c>TMUX_PANE</c>) and a <c>~%N</c> target only
    /// confirm it — a claim that names another pane, or a claim with no token behind it, gives no caller
    /// at all, so the verdict treats the request as coming from outside every session.
    /// </summary>
    private string? CallerProcess(ServerClient client, JsonRpcRequest request)
    {
        var own = CallerIdentity.Of(client, request).ProcessId;
        if (own is null || !TryGetLiveProcess(own, out _)) return null;
        var caller = request.GetStringParam("caller");
        if (string.IsNullOrEmpty(caller) && request.GetStringParam("target") is ['~', .. var seenFrom]) caller = seenFrom;
        if (caller is not ['%', ..]) return own;
        return _panes.ResolveProcess(caller) == own ? own : null;
    }

    /// <summary>
    /// <see cref="PaneKillVerdict"/>, and when it refuses only because the user's window holds the pane,
    /// the user's answer: with <c>force:"user"</c> the question is put in the window and an Allow lets it.
    /// </summary>
    private async Task<PaneRefusal?> PaneVerdictAsync(ServerClient client, JsonRpcRequest request, string? callerPid,
        ManagedProcess target, CancellationToken ct)
    {
        if (PaneKillVerdict(client, request, callerPid, target) is not { } refused) return null;
        var holder = target.GuardedBy;
        if (!OwnershipGuard.IsUserHeld(holder, client) || !OwnershipGuard.AsksUser(OwnershipGuard.ParseForce(request), holder))
            return refused;
        var name = _panes.TryGet(target.Id, out var p) && p.Title is { Length: > 0 } t ? t : target.Model.Name;
        var outcome = await OwnershipGuard.AskUserAsync(client, request, holder!,
            new OwnershipGuard.Subject(target.Id, name), ct);
        return outcome == UserConsent.Outcome.Allowed
            ? null
            : new PaneRefusal(OwnershipGuard.ConsentReason(outcome), OwnershipGuard.DeclinedMessage(outcome), null);
    }

    /// <summary>Why a destructive pane verb was refused.</summary>
    internal sealed record PaneRefusal(string Reason, string Message, string? HolderClientId);

    internal const string OtherSessionMessage = "Refused: that pane is in another session";
    internal const string SessionLeaderMessage = "Refused: that pane is the session's leader";
    internal const string HeldElsewhereMessage = "Refused: another client holds that pane";

    /// <summary>
    /// Whether the caller may END (kill, respawn) or TAKE (join-pane's source) a pane; null when it
    /// may. tmux scoped to what a script can see: its own session, which is the window it runs in and
    /// every window and pane opened from it (<see cref="PaneRegistry.SameSession"/>).
    ///
    /// <list type="bullet">
    /// <item>Its own pane, always.</item>
    /// <item>A pane of its own session, unless it is the session's leader (the user's own tile the
    /// team runs in) or another client holds it — "another" being anyone but the calling connection
    /// and the window that shows the caller's session. This is how a leader kills and respawns its
    /// teammates: the window holds them, and the shim's connection never does.</item>
    /// <item>Anything else — another desktop's terminal, another session's panes, a pane named with
    /// no caller at all — only when the caller holds it, or names its holder in <c>force</c>, which is
    /// <see cref="OwnershipGuard"/>'s rule for <c>process.kill</c>. An unheld pane outside the session
    /// is refused too: it is somebody's headless work, and <c>bctl term kill</c> is the
    /// deliberate way to end a terminal by id.</item>
    /// </list>
    /// </summary>
    internal PaneRefusal? PaneKillVerdict(ServerClient client, JsonRpcRequest request, string? callerPid, ManagedProcess target)
    {
        if (callerPid is not null && callerPid == target.Id) return null;
        var clientId = client.Id;
        var holder = target.GuardedBy;
        PaneRefusal refusal;
        if (callerPid is not null && _panes.SameSession(callerPid, target.Id))
        {
            var leader = _panes.SessionLeaderOf(callerPid);
            if (target.Id == leader)
                refusal = new("session-leader", SessionLeaderMessage, holder);
            else if (string.IsNullOrEmpty(holder) || holder == clientId
                     || IsHeldAs(HolderOf(callerPid), holder, client) || (leader is not null && IsHeldAs(HolderOf(leader), holder, client)))
                return null;
            else
                refusal = new("held-elsewhere", HeldElsewhereMessage, holder);
        }
        else
        {
            refusal = new("other-session", OtherSessionMessage, holder);
        }
        // What process.kill allows: the caller holds it, or names the holder it means to override —
        // never the user's window by id (PaneVerdictAsync asks the user instead). A refusal does not
        // hand a non-window caller the window's id.
        if (!string.IsNullOrEmpty(holder) && OwnershipGuard.MayAct(holder, client, request)) return null;
        return OwnershipGuard.IsUserHeld(holder, client) ? refusal with { HolderClientId = null } : refusal;
    }

    /// <summary>
    /// Whether the caller may open a pane in <paramref name="source"/>'s session; null when it may. A
    /// new pane is a member of that session, and a member may type into and end its teammates
    /// (<see cref="IsRelated"/>, <see cref="PaneKillVerdict"/>) — so joining a session the user's window
    /// holds is only for a member (its token proves it) or the window itself. Otherwise any client
    /// could split a pane off the user's tile and act through it as one of the team.
    /// </summary>
    private PaneRefusal? JoinRefusal(ServerClient client, JsonRpcRequest request, ManagedProcess source)
    {
        var callerPid = CallerProcess(client, request);
        if (callerPid is not null && _panes.SameSession(callerPid, source.Id)) return null;
        var holder = HolderOf(_panes.SessionLeaderOf(source.Id) ?? source.Id);
        return OwnershipGuard.IsUserHeld(holder, client) ? new("other-session", OtherSessionMessage, null) : null;
    }

    /// <summary>
    /// The same holder, or the window on both sides of a live upgrade: it attaches its terminals one by one, so for a moment it holds
    /// one of a session while another is still kept for it.
    /// </summary>
    private static bool IsHeldAs(string? one, string other, ServerClient client) =>
        one == other || (one == OwnershipGuard.ReturningWindow || other == OwnershipGuard.ReturningWindow)
        && client.Callers is { } callers && callers.IsWindow(one) && callers.IsWindow(other);

    private string? HolderOf(string processId) =>
        _processIndex.TryGetValue(processId, out var m) ? m.GuardedBy : null;

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, PaneRefusal refusal, string paneId,
        CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message,
            new { reason = refusal.Reason, target = paneId, holderClientId = refusal.HolderClientId }, ct);

    private static Task NoPaneAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't find pane",
            new { reason = "no-pane", target = request.GetStringParam("target") }, ct);

    /// <summary>
    /// How split-window placed a pane, relayed for the GUI's layout: <c>dir</c> h (side by side, -h)
    /// or v (stacked, the default), <c>before</c> (-b), <c>percent</c> of the target (-p, or -l as
    /// converted by the shim), <c>full</c> (-f).
    /// </summary>
    private static object SplitWire(JsonRpcRequest request)
    {
        var dir = request.GetStringParam("dir") == "h" ? "h" : "v";
        int? percent = request.GetParam("percent") is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out var v)
            && v is > 0 and < 100 ? v : null;
        return new
        {
            dir,
            before = request.GetParam("before") is { ValueKind: JsonValueKind.True },
            percent,
            full = request.GetParam("full") is { ValueKind: JsonValueKind.True },
        };
    }

    /// <summary>
    /// <c>pane.split {target, argv?, cwd?, title?, dir?, before?, percent?, full?}</c> — tmux
    /// <c>split-window</c>. Replies <c>{paneId, windowId, processId, pid}</c>.
    /// </summary>
    private async Task HandlePaneSplit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } source) return;
        if (!_panes.TryGet(source.Id, out var sourcePane)) { await NoPaneAsync(client, request, ct); return; } // resolved above, so only a race with its exit
        if (JoinRefusal(client, request, source) is { } joinRefused)
        {
            await RefuseAsync(client, request, joinRefused, PaneRegistry.PaneId(sourcePane.Number), ct);
            return;
        }
        var (templateRefused, templated) = await ResolveTemplateAsync(client, request, "argv", ct);
        if (templateRefused) return;
        var argv = StringArray(request, "argv");
        var cwd = ValidCwd(request) ?? templated?.Expanded.Cwd;
        var title = Title(request);
        var number = _panes.Allocate();
        title ??= templated?.TitleFor(number);
        ManagedProcess managed;
        try
        {
            managed = await StartPaneAsync(source, number, argv, cwd, ct, templated);
        }
        catch (ExecutableNotFoundException notFound)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = notFound.Reason }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "pane.split", ex, ct);
            return;
        }
        // Beside its source, wherever that has been moved while the program was starting.
        if (_panes.TryGet(source.Id, out var stands)) sourcePane = stands;
        _panes.Bind(managed.Id, number, sourcePane.Window, title, cwd);
        RecordStarter(managed.Id, CallerIdentity.Of(client, request).ProcessId);
        if (request.GetParam("detached") is not { ValueKind: JsonValueKind.True })
        {
            // split-window without -d makes the new pane the window's active one, and its window current.
            _panes.SetActive(sourcePane.Window, managed.Id);
            _panes.SetCurrent(sourcePane.Window);
        }
        managed.AttachAndStartReading(null);
        ServerLog.Log($"pane.split: {PaneRegistry.PaneId(number)} process={managed.Id} window={PaneRegistry.WindowId(sourcePane.Window)} from={source.Id}");

        _panes.TryGet(managed.Id, out var pane);
        TellWindow(sourcePane.Window, "process.paneOpened", new
        {
            pane = PaneWire(managed, pane!, cwd),
            sourceProcessId = source.Id,
            rootProcessId = _panes.RootOf(sourcePane.Window),
            split = SplitWire(request),
        });
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(number),
            windowId = PaneRegistry.WindowId(sourcePane.Window),
            processId = managed.Id,
            pid = managed.Model.Pid,
        }, ct);
    }

    /// <summary>
    /// <c>pane.respawn {target, argv?, cwd?, kill?}</c> — tmux <c>respawn-pane</c>: a new terminal
    /// under the same pane id; with <c>kill</c> the running one is ended. The window is told
    /// (<c>process.paneRespawned</c>, naming the process it replaces) before the old one ends, so its
    /// tile is swapped rather than shown exiting.
    /// </summary>
    private async Task HandlePaneRespawn(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } old) return;
        if (!_panes.TryGet(old.Id, out var pane)) { await NoPaneAsync(client, request, ct); return; }
        var kill = request.GetParam("kill") is { ValueKind: JsonValueKind.True };
        if (!kill)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "pane still active",
                new { reason = "pane-active", target = PaneRegistry.PaneId(pane.Number) }, ct);
            return;
        }
        if (await PaneVerdictAsync(client, request, CallerProcess(client, request), old, ct) is { } refused)
        {
            await RefuseAsync(client, request, refused, PaneRegistry.PaneId(pane.Number), ct);
            return;
        }
        var cwd = ValidCwd(request) ?? pane.Cwd;
        ManagedProcess managed;
        ServerClient? holder;
        // Under way until the new one is its tile's: a desktop that is shut down meanwhile waits for it.
        var start = TileStarts.Replacing(old.Id, TileStarts.DigestOf(old.Model.Command, StringArray(request, "argv") ?? old.Model.Args));
        try
        {
            managed = await StartPaneAsync(old, pane.Number, StringArray(request, "argv"), cwd, ct);
            // The window the pane is in now: it may have been broken out or joined while the new program was starting.
            if (_panes.TryGet(old.Id, out var stands)) pane = stands;
            // Tell whoever holds the window BEFORE the pane moves: the old process may be the only one
            // in it with a holder yet.
            holder = WindowHolder(pane.Window);
            if (!_panes.Rebind(old.Id, managed.Id))
            {
                // The pane went while its new program was starting: it ended, or another respawn took it. The new one has no pane
                // to be seen in and no window that hears of it, so it does not stay. Nor is it ever its tile's: the tile would
                // name a program that was ended, and a shutdown of its desktop miss the one that has the pane.
                ServerLog.Log($"pane.respawn: {PaneRegistry.PaneId(pane.Number)} went meanwhile; ending process={managed.Id}");
                managed.AttachAndStartReading(null);
                await EndProcessAsync(managed, ct);
                await NoPaneAsync(client, request, ct);
                return;
            }
            TileStarts.Replaced(old.Id, managed.Id, TileStarts.DigestOf(managed.Model.Command, managed.Model.Args));
            start?.StartedAs(managed.Id);
        }
        catch (ExecutableNotFoundException notFound)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = notFound.Reason }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "pane.respawn", ex, ct);
            return;
        }
        // When this got nowhere, a window that waited to start the tile looks again: it did not ask for this command, and
        // another respawn's program may have the pane.
        finally { start?.Finish(abandoned: true); }
        // A new command of whoever asked for it; a pane that respawns itself still runs for the one that started it.
        var asker = CallerIdentity.Of(client, request).ProcessId;
        RecordStarter(managed.Id, asker == old.Id ? _startedBy.GetValueOrDefault(old.Id) : asker);
        if (cwd is not null) _panes.SetCwd(managed.Id, cwd);
        managed.AttachAndStartReading(null);
        ServerLog.Log($"pane.respawn: {PaneRegistry.PaneId(pane.Number)} process={managed.Id} replaces={old.Id}");
        if (holder is not null)
        {
            _ = holder.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.paneRespawned", new
            {
                pane = PaneWire(managed, pane with { Cwd = cwd }, cwd),
                replacesProcessId = old.Id,
            }), CancellationToken.None);
        }
        await EndProcessAsync(old, ct);
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(pane.Number),
            processId = managed.Id,
            pid = managed.Model.Pid,
        }, ct);
    }

    /// <summary>
    /// <c>pane.kill {target, caller?, others?, force?}</c> — tmux <c>kill-pane</c>: ends the pane's
    /// terminal through the same path as <c>process.kill</c> (<see cref="EndProcessAsync"/>) and tells
    /// its window (<c>process.paneClosed</c>) to take the tile away rather than leave it exited.
    /// Refused per <see cref="PaneKillVerdict"/>.
    ///
    /// <para>
    /// <c>others</c> is <c>kill-pane -a</c>: every live pane of the target's window except the target,
    /// chosen here rather than by the shim. The window's leader and the session's leader are kept, as
    /// is any pane the verdict refuses; the reply lists what was killed and what was kept, and why.
    /// </para>
    /// </summary>
    private async Task HandlePaneKill(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } managed) return;
        // Resolved above, so only its exit since: still a reply, never a silence.
        if (!_panes.TryGet(managed.Id, out var pane)) { await NoPaneAsync(client, request, ct); return; }
        var caller = CallerProcess(client, request);
        if (request.GetParam("others") is { ValueKind: JsonValueKind.True })
        {
            await KillOthersAsync(client, request, caller, managed, pane, ct);
            return;
        }
        if (await PaneVerdictAsync(client, request, caller, managed, ct) is { } refused)
        {
            await RefuseAsync(client, request, refused, PaneRegistry.PaneId(pane.Number), ct);
            return;
        }
        // The user may have taken a minute to answer: the window to tell is the one the pane is in now.
        if (!_panes.TryGet(managed.Id, out pane)) { await NoPaneAsync(client, request, ct); return; }
        var outcome = await KillPaneAsync(managed, pane, ct);
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(pane.Number),
            processId = managed.Id,
            exited = outcome != PtyTermination.Outcome.Unconfirmed,
        }, ct);
    }

    private async Task<PtyTermination.Outcome> KillPaneAsync(ManagedProcess managed, PaneRegistry.Pane pane, CancellationToken ct)
    {
        TellWindow(pane.Window, "process.paneClosed", new
        {
            processId = managed.Id,
            paneId = PaneRegistry.PaneId(pane.Number),
        });
        ServerLog.Log($"pane.kill: {PaneRegistry.PaneId(pane.Number)} process={managed.Id}");
        return await EndProcessAsync(managed, ct);
    }

    private async Task KillOthersAsync(ServerClient client, JsonRpcRequest request, string? caller,
        ManagedProcess target, PaneRegistry.Pane targetPane, CancellationToken ct)
    {
        var windowLeader = _panes.RootOf(targetPane.Window);
        var sessionLeader = _panes.SessionLeaderOf(target.Id);
        var killed = new List<string>();
        var kept = new List<object>();
        // The caller last: ending it may end the program that asked.
        var others = _panes.InWindow(targetPane.Window)
            .Where(p => p.ProcessId != target.Id)
            .OrderBy(p => p.ProcessId == caller ? 1 : 0)
            .ToList();
        foreach (var (pid, pane) in others)
        {
            if (!TryGetLiveProcess(pid, out var managed)) continue;
            // Ending the ones before it takes seconds, and this one may have been broken out into a window of its own meanwhile.
            if (!_panes.TryGet(pid, out var now) || now.Window != targetPane.Window) continue;
            var paneId = PaneRegistry.PaneId(pane.Number);
            if (pid == windowLeader || pid == sessionLeader)
            {
                kept.Add(new { paneId, reason = "leader", holderClientId = (string?)null });
                continue;
            }
            if (PaneKillVerdict(client, request, caller, managed) is { } refused)
            {
                kept.Add(new { paneId, reason = refused.Reason, holderClientId = refused.HolderClientId });
                continue;
            }
            await KillPaneAsync(managed, pane, ct);
            killed.Add(paneId);
        }
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(targetPane.Number),
            windowId = PaneRegistry.WindowId(targetPane.Window),
            killed,
            kept,
        }, ct);
    }

    /// <summary>
    /// <c>pane.setTitle {target, title}</c> — tmux <c>select-pane -T</c>. The window names the tile
    /// after it (<c>process.paneTitled</c>): agent teams title each teammate's pane with its name.
    /// </summary>
    private async Task HandlePaneSetTitle(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } managed) return;
        if (!_panes.TryGet(managed.Id, out var pane)) { await NoPaneAsync(client, request, ct); return; }
        var title = Title(request) ?? "";
        _panes.SetTitle(managed.Id, title);
        if (title.Length > 0)
            TellWindow(pane.Window, "process.paneTitled", new { processId = managed.Id, title });
        await client.ReplyAsync(request, new { paneId = PaneRegistry.PaneId(pane.Number), title }, ct);
    }

    private static string? WindowName(JsonRpcRequest request) =>
        request.GetStringParam("name") is { } n && n.Trim() is { Length: > 0 } trimmed
            ? new string(trimmed.Where(c => !char.IsControl(c)).Take(PaneRegistry.MaxWindowNameChars).ToArray())
            : null;

    /// <summary>The name a window answers to: its own, else its desktop's, else its first pane's program.</summary>
    private string WindowLabel(int window, IReadOnlyDictionary<string, (string Id, string Name)>? desktops)
    {
        if (_panes.WindowName(window) is { } named) return named;
        var panes = _panes.InWindow(window);
        foreach (var (pid, _) in panes)
            if (desktops is not null && desktops.TryGetValue(pid, out var d) && d.Name.Length > 0) return d.Name;
        return panes is [var first, ..] && _processIndex.TryGetValue(first.ProcessId, out var m)
            ? Path.GetFileNameWithoutExtension(m.Model.Command) : "";
    }

    /// <summary>
    /// <c>pane.newWindow {target, argv?, cwd?, name?, detached?}</c> — tmux <c>new-window</c> and
    /// <c>new-session -d</c>: a terminal in the session of the pane the target names, in a window of
    /// its own, on a new desktop of this daemon. The window that asked is told
    /// (<c>process.windowOpened</c>), so the desktop appears as a tab — the active one only when that
    /// window has focus and <c>-d</c> was not given; the GUI decides that. Replies
    /// <c>{paneId, windowId, processId, pid, desktopId}</c>.
    /// </summary>
    private async Task HandlePaneNewWindow(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } source) return;
        if (!_panes.TryGet(source.Id, out var sourcePane)) { await NoPaneAsync(client, request, ct); return; }
        if (JoinRefusal(client, request, source) is { } joinRefused)
        {
            await RefuseAsync(client, request, joinRefused, PaneRegistry.PaneId(sourcePane.Number), ct);
            return;
        }
        var name = WindowName(request);
        var detached = request.GetParam("detached") is { ValueKind: JsonValueKind.True };
        var cwd = ValidCwd(request);
        var number = _panes.Allocate();
        ManagedProcess managed;
        try
        {
            managed = await StartPaneAsync(source, number, StringArray(request, "argv"), cwd, ct);
        }
        catch (ExecutableNotFoundException notFound)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = notFound.Reason }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "pane.newWindow", ex, ct);
            return;
        }
        // Its own window, numbered by its pane, like every spawn; opened from the asker's window.
        _panes.Bind(managed.Id, number, number, title: null, cwd);
        RecordStarter(managed.Id, CallerIdentity.Of(client, request).ProcessId);
        _panes.SetWindowName(number, name);
        _panes.SetOpener(number, sourcePane.Window);
        if (!detached) _panes.SetCurrent(number);
        managed.AttachAndStartReading(null);
        var label = name ?? Path.GetFileNameWithoutExtension(managed.Model.Command);
        var desktopId = NewWindowDesktop(number, label);
        ServerLog.Log($"pane.newWindow: {PaneRegistry.PaneId(number)} process={managed.Id} desktop={desktopId ?? "-"} from={source.Id}");

        _panes.TryGet(managed.Id, out var pane);
        if (desktopId is not null)
        {
            TellWindow(sourcePane.Window, "process.windowOpened", new
            {
                desktop = new { id = desktopId, name = label },
                pane = PaneWire(managed, pane!, cwd),
                sourceProcessId = source.Id,
                detached,
            });
        }
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(number),
            windowId = PaneRegistry.WindowId(number),
            processId = managed.Id,
            pid = managed.Model.Pid,
            desktopId,
        }, ct);
    }

    private string? NewWindowDesktop(int window, string label)
    {
        string? id = null;
        try { id = CreateWindowDesktop?.Invoke(label); }
        catch (Exception ex) { ServerLog.Log($"pane: desktop for window failed: {ex.GetType().Name}"); }
        if (id is not null) _panes.SetWindowDesktop(window, id);
        return id;
    }

    /// <summary>
    /// <c>pane.break {target, name?, detached?}</c> — tmux <c>break-pane</c>: the pane leaves its
    /// window for a window of its own, on a new desktop; its terminal keeps running. The GUI moves its
    /// tile there (<c>process.windowOpened</c> with <c>movedProcessId</c>).
    /// </summary>
    private async Task HandlePaneBreak(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } managed) return;
        if (!_panes.TryGet(managed.Id, out var pane)) { await NoPaneAsync(client, request, ct); return; }
        if (_panes.InWindow(pane.Window).Count(p => TryGetLiveProcess(p.ProcessId, out _)) < 2)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't break with only one pane",
                new { reason = "one-pane", target = PaneRegistry.PaneId(pane.Number) }, ct);
            return;
        }
        var oldWindow = pane.Window;
        // A teammate takes its own number as its window; a leader's number IS its window, so it gets
        // a fresh one (never a pane number, so it collides with nothing).
        var window = pane.Number == pane.Window ? _panes.Allocate() : pane.Number;
        var holder = WindowHolder(oldWindow);
        var name = WindowName(request);
        var label = name ?? pane.Title ?? Path.GetFileNameWithoutExtension(managed.Model.Command);
        _panes.Move(managed.Id, window);
        _panes.SetWindowName(window, name);
        _panes.SetOpener(window, oldWindow);
        if (request.GetParam("detached") is not { ValueKind: JsonValueKind.True }) _panes.SetCurrent(window);
        var desktopId = NewWindowDesktop(window, label);
        ServerLog.Log($"pane.break: {PaneRegistry.PaneId(pane.Number)} window={PaneRegistry.WindowId(window)} desktop={desktopId ?? "-"}");
        if (holder is not null && desktopId is not null)
        {
            _ = holder.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.windowOpened", new
            {
                desktop = new { id = desktopId, name = label },
                movedProcessId = managed.Id,
                sourceProcessId = managed.Id,
                detached = request.GetParam("detached") is { ValueKind: JsonValueKind.True },
            }), CancellationToken.None);
        }
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(pane.Number),
            windowId = PaneRegistry.WindowId(window),
            desktopId,
        }, ct);
    }

    /// <summary>
    /// <c>pane.join {source, target, dir?, before?, percent?, full?}</c> — tmux <c>join-pane -s -t</c>
    /// (and <c>move-pane</c>): the source pane joins the target's window, split beside the target.
    /// </summary>
    private async Task HandlePaneJoin(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sourceTarget = request.GetStringParam("source");
        if (_panes.ResolveProcess(sourceTarget) is not { } sourcePid || !TryGetLiveProcess(sourcePid, out _))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't find pane",
                new { reason = "no-pane", target = sourceTarget }, ct);
            return;
        }
        if (await ResolvePaneAsync(client, request, ct) is not { } target) return;
        if (!_panes.TryGet(target.Id, out var targetPane) || !_panes.TryGet(sourcePid, out var sourcePane))
        {
            await NoPaneAsync(client, request, ct);
            return;
        }
        // Taking a pane into this session would make it this session's to kill: the same verdict.
        if (_processIndex.TryGetValue(sourcePid, out var sourceProcess)
            && await PaneVerdictAsync(client, request, CallerProcess(client, request), sourceProcess, ct) is { } refused)
        {
            await RefuseAsync(client, request, refused, PaneRegistry.PaneId(sourcePane.Number), ct);
            return;
        }
        if (sourcePid == target.Id)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "source and target panes must be different",
                new { reason = "same-pane" }, ct);
            return;
        }
        // Either pane may have ended or moved while the user was asked: join the target where it is now.
        if (!_panes.TryGet(target.Id, out targetPane) || !_panes.Move(sourcePid, targetPane.Window))
        {
            await NoPaneAsync(client, request, ct);
            return;
        }
        TellWindow(targetPane.Window, "process.paneLayout", new
        {
            processId = sourcePid,
            op = "join",
            otherProcessId = target.Id,
            split = SplitWire(request),
        });
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(sourcePane.Number),
            windowId = PaneRegistry.WindowId(targetPane.Window),
        }, ct);
    }

    /// <summary>
    /// <c>pane.layout {target, op, …}</c> — the layout commands, relayed to the window as
    /// <c>process.paneLayout</c>: <c>select-layout {layout}</c>, <c>focus</c> (select-pane -t),
    /// <c>select-dir {direction}</c> (-L/-R/-U/-D), <c>resize {direction, cells}</c>,
    /// <c>resize-to {axis, cells | percent}</c> (-x/-y), <c>zoom</c> (-Z), <c>swap {other}</c>.
    /// The pane's size in cells goes with it so the GUI can turn cells into a share.
    /// </summary>
    private async Task HandlePaneLayout(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var op = request.GetStringParam("op") ?? "";
        if (!LayoutOps.Contains(op))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "unknown layout command",
                new { reason = "bad-op", op }, ct);
            return;
        }
        var layout = request.GetStringParam("layout");
        if (op == "select-layout" && (layout is null || !LayoutNames.Contains(layout)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "invalid layout",
                new { reason = "bad-layout", layout }, ct);
            return;
        }
        var direction = request.GetStringParam("direction");
        if (op is "select-dir" or "resize" && direction is not ("L" or "R" or "U" or "D"))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "invalid direction",
                new { reason = "bad-direction" }, ct);
            return;
        }
        var axis = request.GetStringParam("axis");
        if (op == "resize-to" && axis is not ("x" or "y"))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "invalid size",
                new { reason = "bad-axis" }, ct);
            return;
        }
        if (await ResolvePaneAsync(client, request, ct) is not { } managed) return;
        if (!_panes.TryGet(managed.Id, out var pane)) { await NoPaneAsync(client, request, ct); return; }
        string? other = null;
        if (op == "swap")
        {
            var otherTarget = request.GetStringParam("other");
            if (_panes.ResolveProcess(otherTarget) is not { } otherPid || !TryGetLiveProcess(otherPid, out _))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't find pane",
                    new { reason = "no-pane", target = otherTarget }, ct);
                return;
            }
            other = otherPid;
        }
        if (op == "focus")
        {
            _panes.SetActive(pane.Window, managed.Id);
            _panes.SetCurrent(pane.Window);
        }
        static int? Int(JsonRpcRequest r, string name) =>
            r.GetParam(name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var v) && v is >= 0 and <= 10_000 ? v : null;
        TellWindow(pane.Window, "process.paneLayout", new
        {
            processId = managed.Id,
            op,
            layout,
            panes = op == "select-layout"
                ? _panes.InWindow(pane.Window).Where(p => TryGetLiveProcess(p.ProcessId, out _)).Select(p => p.ProcessId).ToArray()
                : null,
            direction,
            cells = Int(request, "cells"),
            percent = Int(request, "percent") is { } pc && pc <= 100 ? pc : (int?)null,
            axis,
            paneCols = managed.Model.Cols,
            paneRows = managed.Model.Rows,
            otherProcessId = other,
        });
        await client.ReplyAsync(request, new { paneId = PaneRegistry.PaneId(pane.Number), op }, ct);
    }

    /// <summary><c>pane.renameWindow {target, name}</c> — tmux <c>rename-window</c>.</summary>
    private async Task HandlePaneRenameWindow(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var target = request.GetStringParam("target");
        if (_panes.ResolveWindow(target) is not { } window)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't find window",
                new { reason = "no-pane", target }, ct);
            return;
        }
        _panes.SetWindowName(window, WindowName(request));
        await client.ReplyAsync(request, new { windowId = PaneRegistry.WindowId(window), name = _panes.WindowName(window) }, ct);
    }

    /// <summary>
    /// <c>pane.windows {target?}</c> — <c>list-windows</c>: every window with a live pane, its name
    /// (its own, its desktop's, or its program's), pane count and desktop; <c>current</c> is the
    /// window of the target.
    /// </summary>
    private async Task HandlePaneWindows(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        IReadOnlyDictionary<string, (string Id, string Name)>? desktops = null;
        try { desktops = DesktopsOfProcesses?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"pane.windows: desktop lookup failed: {ex.GetType().Name}"); }
        var current = _panes.ResolveWindow(request.GetStringParam("target"));
        var windows = _panes.Windows()
            .Select(w => (Window: w, Live: _panes.InWindow(w).Where(p => TryGetLiveProcess(p.ProcessId, out _)).ToList()))
            .Where(w => w.Live.Count > 0)
            .Select((w, index) =>
            {
                string? desktopId = _panes.WindowDesktop(w.Window);
                if (desktopId is null && desktops is not null)
                    foreach (var (pid, _) in w.Live)
                        if (desktops.TryGetValue(pid, out var d)) { desktopId = d.Id; break; }
                var active = _panes.ActiveOf(w.Window) ?? w.Live[0].ProcessId;
                return new
                {
                    windowId = PaneRegistry.WindowId(w.Window),
                    index,
                    name = WindowLabel(w.Window, desktops),
                    panes = w.Live.Count,
                    activePaneId = _panes.TryGet(active, out var ap) ? PaneRegistry.PaneId(ap.Number) : null,
                    desktopId,
                    current = w.Window == current,
                };
            })
            .ToList();
        await client.ReplyAsync(request, new { windows }, ct);
    }

    private static string? Title(JsonRpcRequest request) =>
        request.GetStringParam("title") is { } t && t.Trim() is { Length: > 0 } trimmed
            ? new string(trimmed.Where(c => !char.IsControl(c)).Take(MaxPaneTitleChars).ToArray())
            : null;

    /// <summary>
    /// <c>pane.list {target}</c> — the window a pane or window target names (<c>list-panes</c>,
    /// <c>display-message</c>): its live panes, leader first, and <c>focus</c>, the pane the target
    /// itself names (the leader for a window target). <c>defaultShell</c> answers
    /// <c>show-options default-shell</c>.
    /// </summary>
    private async Task HandlePaneList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var target = request.GetStringParam("target");
        if (_panes.ResolveWindow(target) is not { } window)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "can't find window",
                new { reason = "no-pane", target }, ct);
            return;
        }
        var live = _panes.InWindow(window).Where(p => TryGetLiveProcess(p.ProcessId, out _)).ToList();
        var firstLive = live.FirstOrDefault().ProcessId;
        var rows = live
            .Select((p, index) =>
            {
                _processIndex.TryGetValue(p.ProcessId, out var m);
                return new
                {
                    paneId = PaneRegistry.PaneId(p.Pane.Number),
                    index,
                    processId = p.ProcessId,
                    pid = m?.Model.Pid,
                    command = m?.Model.Command,
                    cols = m?.Model.Cols,
                    rows = m?.Model.Rows,
                    title = p.Pane.Title,
                    cwd = p.Pane.Cwd,
                    active = p.ProcessId == (_panes.ActiveOf(window) ?? firstLive),
                };
            })
            .ToList();
        var focus = target is { Length: > 0 } && target[0] != '@' && _panes.ResolveProcess(target) is { } pid
            && _panes.TryGet(pid, out var focusPane)
            ? PaneRegistry.PaneId(focusPane.Number)
            // A window names its active pane, as in tmux (the leader until a split or select-pane).
            : rows.FirstOrDefault(r => r.active)?.paneId ?? rows.FirstOrDefault()?.paneId;
        await client.ReplyAsync(request, new
        {
            windowId = PaneRegistry.WindowId(window),
            windowName = WindowLabel(window, null),
            focus,
            panes = rows,
            defaultShell = PosixShell(),
        }, ct);
    }
}
