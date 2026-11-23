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
        int Cols, int Rows, string PaneId);

    /// <summary>Test seam: starts a pane's terminal without a session manager or a real PTY.</summary>
    internal Func<PaneSpawn, CancellationToken, Task<ManagedProcess>>? SpawnPaneOverride { get; set; }

    private void RegisterPaneMethods()
    {
        Register("pane.split", HandlePaneSplit);
        Register("pane.respawn", HandlePaneRespawn);
        Register("pane.kill", HandlePaneKill);
        Register("pane.list", HandlePaneList);
        Register("pane.setTitle", HandlePaneSetTitle);
    }

    private Task<ManagedProcess> SpawnPaneAsync(PaneSpawn spawn, CancellationToken ct)
    {
        if (SpawnPaneOverride is { } fake) return fake(spawn, ct);
        if (!_sessionManagers.TryGetValue(spawn.SessionManagerId, out var sm))
            throw new InvalidOperationException("The pane's session has ended");
        return sm.SpawnProcessAsync(spawn.Command, spawn.Args, spawn.Cols, spawn.Rows, OnProcessExited, ct,
            usePty: true, cwdOverride: spawn.Cwd, extraEnv: null, tmuxPane: spawn.PaneId);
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
        foreach (var (pid, _) in _panes.InWindow(window))
            if (TryGetOwnerClient(pid, out var owner)) return owner;
        return null;
    }

    private void TellWindow(int window, string method, object payload)
    {
        if (WindowHolder(window) is not { } owner) return;
        _ = owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification(method, payload), CancellationToken.None);
    }

    /// <summary>Starts a pane's terminal and indexes it under <paramref name="number"/>; reading starts unheld.</summary>
    private async Task<ManagedProcess> StartPaneAsync(ManagedProcess source, int number, string[] argv,
        string? cwd, CancellationToken ct)
    {
        var (command, args) = PaneCommand(argv);
        var managed = await SpawnPaneAsync(new PaneSpawn(source.Model.SessionManagerId, command, args, cwd,
            source.Model.Cols > 0 ? source.Model.Cols : 80, source.Model.Rows > 0 ? source.Model.Rows : 24,
            PaneRegistry.PaneId(number)), ct);
        _processIndex.TryAdd(managed.Id, managed);
        managed.SuspensionChanged = PublishSuspension;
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
        args = Array.Empty<string>(),
        cwd,
        title = pane.Title,
    };

    /// <summary>
    /// <c>pane.split {target, argv?, cwd?, title?}</c> — tmux <c>split-window</c>. Replies
    /// <c>{paneId, windowId, processId, pid}</c>.
    /// </summary>
    private async Task HandlePaneSplit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } source) return;
        if (!_panes.TryGet(source.Id, out var sourcePane)) return; // resolved above, so only a race with its exit
        var argv = StringArray(request, "argv");
        var cwd = ValidCwd(request);
        var title = Title(request);
        var number = _panes.Allocate();
        ManagedProcess managed;
        try
        {
            managed = await StartPaneAsync(source, number, argv, cwd, ct);
        }
        catch (ExecutableNotFoundException notFound)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = "not-found" }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "pane.split", ex, ct);
            return;
        }
        _panes.Bind(managed.Id, number, sourcePane.Window, title, cwd);
        managed.AttachAndStartReading(null);
        ServerLog.Log($"pane.split: {PaneRegistry.PaneId(number)} process={managed.Id} window={PaneRegistry.WindowId(sourcePane.Window)} from={source.Id}");

        _panes.TryGet(managed.Id, out var pane);
        TellWindow(sourcePane.Window, "process.paneOpened", new
        {
            pane = PaneWire(managed, pane!, cwd),
            sourceProcessId = source.Id,
            rootProcessId = _panes.RootOf(sourcePane.Window),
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
        if (!_panes.TryGet(old.Id, out var pane)) return;
        var kill = request.GetParam("kill") is { ValueKind: JsonValueKind.True };
        if (!kill)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "pane still active",
                new { reason = "pane-active", target = PaneRegistry.PaneId(pane.Number) }, ct);
            return;
        }
        var cwd = ValidCwd(request) ?? pane.Cwd;
        ManagedProcess managed;
        try
        {
            managed = await StartPaneAsync(old, pane.Number, StringArray(request, "argv"), cwd, ct);
        }
        catch (ExecutableNotFoundException notFound)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = "not-found" }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "pane.respawn", ex, ct);
            return;
        }
        // Tell whoever holds the window BEFORE the pane moves: the old process may be the only one
        // in it with a holder yet.
        var holder = WindowHolder(pane.Window);
        _panes.Rebind(old.Id, managed.Id);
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
        await old.TerminateAsync();
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(pane.Number),
            processId = managed.Id,
            pid = managed.Model.Pid,
        }, ct);
    }

    /// <summary>
    /// <c>pane.kill {target}</c> — tmux <c>kill-pane</c>: ends the pane's terminal and tells its
    /// window (<c>process.paneClosed</c>) to take the tile away rather than leave it exited.
    /// </summary>
    private async Task HandlePaneKill(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } managed) return;
        if (!_panes.TryGet(managed.Id, out var pane)) return;
        TellWindow(pane.Window, "process.paneClosed", new
        {
            processId = managed.Id,
            paneId = PaneRegistry.PaneId(pane.Number),
        });
        var outcome = await managed.TerminateAsync();
        await client.ReplyAsync(request, new
        {
            paneId = PaneRegistry.PaneId(pane.Number),
            processId = managed.Id,
            exited = outcome != PtyTermination.Outcome.Unconfirmed,
        }, ct);
    }

    /// <summary>
    /// <c>pane.setTitle {target, title}</c> — tmux <c>select-pane -T</c>. The window names the tile
    /// after it (<c>process.paneTitled</c>): agent teams title each teammate's pane with its name.
    /// </summary>
    private async Task HandlePaneSetTitle(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolvePaneAsync(client, request, ct) is not { } managed) return;
        if (!_panes.TryGet(managed.Id, out var pane)) return;
        var title = Title(request) ?? "";
        _panes.SetTitle(managed.Id, title);
        if (title.Length > 0)
            TellWindow(pane.Window, "process.paneTitled", new { processId = managed.Id, title });
        await client.ReplyAsync(request, new { paneId = PaneRegistry.PaneId(pane.Number), title }, ct);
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
        var rows = _panes.InWindow(window)
            .Where(p => TryGetLiveProcess(p.ProcessId, out _))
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
                    active = index == 0,
                };
            })
            .ToList();
        var focus = target is { Length: > 0 } && target[0] != '@' && _panes.ResolveProcess(target) is { } pid
            && _panes.TryGet(pid, out var focusPane)
            ? PaneRegistry.PaneId(focusPane.Number)
            : rows.FirstOrDefault()?.paneId;
        await client.ReplyAsync(request, new
        {
            windowId = PaneRegistry.WindowId(window),
            focus,
            panes = rows,
            defaultShell = PosixShell(),
        }, ct);
    }
}
