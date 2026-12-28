using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.spawnInProject {project, shell?}</c>: "New terminal here" — the user's shell, started in a project's checkout on
/// this host, for a client that holds no terminal of its own (the phone, through the web host: W3-contract.md §3.6).
///
/// <para>
/// The client names a project KEY, never a path or a command: the daemon decides where (<see cref="ProjectRoot"/>, the
/// registry's own record of the project's checkouts) and what (<see cref="ShellResolver.GetDefaultShell"/>, the user's
/// shell, or one of this host's Windows shells by its <c>shell.list</c> name). It starts in one of this daemon's live session managers, unheld — like a tmux split — so no client's
/// disconnect ends it and the window's dock lists it as unplaced until a desktop shows it. A host with no live session
/// manager has nothing to start it in and says so (<c>no-session</c>); nothing here connects a session.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Where a project's terminal starts (<see cref="Projects.ProjectRegistry.RootOf"/>), by key; once wired.</summary>
    internal Func<string, string?>? ProjectRoot { get; set; }

    /// <summary>Test seam: the spawn itself (a real one needs a PowerShell-hosted session manager).</summary>
    internal Func<string, string, string, CancellationToken, Task<ManagedProcess>>? SpawnInProjectOverride { get; set; }

    internal const int MaxProjectKeyChars = 2048;

    /// <summary>
    /// The session manager a terminal nobody named a session for starts under: any live one of this daemon, as it runs
    /// as the daemon's user wherever it starts. Never a tab on another host whose commands this daemon carries
    /// (PowerShell remoting): that one starts no programs here, and ids are random, so it was picked whenever its id
    /// sorted first. Null when there is none, which is "no session yet", not a failed start.
    /// </summary>
    internal SessionManagerInstance? AnyLocalManager
        => _sessionManagers.Values.Where(m => m.ConnectionKind != BeagleTerm.Sessions.ConnectionKind.PsRemote)
            .OrderBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();

    private void RegisterProjectTerminalMethods() => Register("process.spawnInProject", RpcWork.NewWork, HandleSpawnInProject);

    private async Task HandleSpawnInProject(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var key = request.GetStringParam("project");
        if (string.IsNullOrEmpty(key) || key.Length > MaxProjectKeyChars || key.Any(char.IsControl))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Name the project",
                new { reason = "bad-request" }, ct);
            return;
        }
        if (ProjectRoot?.Invoke(key) is not { } root)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That project has no folder on this host",
                new { reason = "no-folder" }, ct);
            return;
        }
        // The one choice of program a client has: a Windows shell of this host, by name (shell.list).
        var chosen = request.GetStringParam("shell");
        if (!string.IsNullOrEmpty(chosen) && WindowsShells.WindowsShellCommand.NameOf(chosen) is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That shell is not one this host offers",
                new { reason = "bad-request" }, ct);
            return;
        }
        var sm = AnyLocalManager;
        if (sm is null && SpawnInProjectOverride is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Open BeagleTerm on your computer to start a terminal on this host", new { reason = "no-session" }, ct);
            return;
        }

        var shell = string.IsNullOrEmpty(chosen) ? ShellResolver.GetDefaultShell() : chosen;
        ManagedProcess managed;
        try
        {
            if (SpawnInProjectOverride is { } fake)
                managed = await fake(sm?.Id ?? "", shell, root, ct);
            else
            {
                var pane = _panes.Allocate();
                managed = await sm!.SpawnProcessAsync(shell, [], 80, 24, OnProcessExited, ct, usePty: true, cwdOverride: root,
                    tmuxPane: PaneRegistry.PaneId(pane));
                _panes.Bind(managed.Id, pane, window: pane, title: null, cwd: root);
            }
        }
        catch (ExecutableNotFoundException no) when (no is WindowsShells.WindowsShellUnavailableException or ProgramBlockedException
            or WorkingFolderMissingException)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, no.Message, new { reason = no.Reason }, ct);
            return;
        }
        catch (PtyHost.PtyHostSpawnUnsureException ex)
        {
            RpcErrorScrub.LogFault("process.spawnInProject", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, ex.Message,
                new { reason = PtyHost.PtyHostSpawnUnsureException.Reason }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"process.spawnInProject failed: {ex.GetType().Name}");
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, "The terminal could not be started",
                new { reason = "spawn-failed" }, ct);
            return;
        }
        managed.LaunchCwd = root;
        _processIndex.TryAdd(managed.Id, managed);
        WireIndexed(managed);
        _operations?.Begin("process", managed.Id, managed.Model.SessionManagerId, shell);
        ServerLog.Log($"process.spawnInProject: id={managed.Id} sm={managed.Model.SessionManagerId} shell={shell}");
        await client.ReplyAsync(request, new
        {
            processId = managed.Id,
            sessionManagerId = managed.Model.SessionManagerId,
            name = managed.Model.Name,
        }, ct);
        // Unheld: nobody attached it, so start reading now (a split does the same once its window has been told).
        managed.AttachAndStartReading(null);
        NudgeActivity();
    }
}
