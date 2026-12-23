using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.UiActions;
using BeagleTerm.Utilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The two terminals a UI action starts (docs/features/ui-actions.md): the action's own command, which runs unheld and
/// shown nowhere — a short-lived worker whose questions reach the user as posts, kept out of the dock's Unplaced list —
/// and the terminal its result asks for, which starts unheld like a backlog item's and is shown by asking the windows to
/// place it (<c>desktop.placeRequested</c>, with <c>focus</c>), on the run's desktop or on a new one this daemon makes.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Whether a process is an action run's command; wired to the runner. Such a process is never "unplaced".</summary>
    internal Func<string, bool>? IsActionRunProcess { get; set; }

    private bool IsActionRun(string processId) => IsActionRunProcess?.Invoke(processId) ?? false;

    /// <summary>Test seam: the spawn of either terminal (argv, cwd, extra environment).</summary>
    internal Func<IReadOnlyList<string>, string, IReadOnlyDictionary<string, string>?, CancellationToken, Task<ManagedProcess>>? SpawnActionOverride { get; set; }

    /// <summary>Starts an action's command unheld in <paramref name="cwd"/>, with the run's variables. Returns its process id.</summary>
    internal async Task<string> SpawnActionAsync(IReadOnlyList<string> argv, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        // Named for its action: its questions and notices say "New agent here", not the command line that runs it.
        var managed = await SpawnUnheldAsync(argv, cwd, env, env.GetValueOrDefault("BEAGLE_ACTION_TITLE"), ct).ConfigureAwait(false);
        ServerLog.Log($"action: run process={managed.Id} command={CommandLog.Name(argv[0], argv.Skip(1).ToArray())}");
        return managed.Id;
    }

    /// <summary>
    /// Starts the terminal an action's result asked for and asks the windows to show it (focused when the user ran it): on
    /// <paramref name="desktop"/> (the run's) for a tile, or on a desktop made for it. Returns its process id and the desktop asked for.
    /// </summary>
    internal async Task<(string ProcessId, string? Desktop)> SpawnPlacedForActionAsync(UiActionOpen open, string? desktop, bool focus,
        CancellationToken ct)
    {
        var managed = await SpawnUnheldAsync(open.Argv, open.Cwd, null, open.Title, ct).ConfigureAwait(false);
        var target = desktop;
        if (open.Placement == UiActionRules.PlacementDesktop || target is null)
        {
            // A new desktop of this host's, named for what runs there. No store (a test daemon) or the limit: the window's own.
            target = open.Placement == UiActionRules.PlacementDesktop
                ? CreateWindowDesktop?.Invoke(open.Title ?? Path.GetFileName(open.Cwd)) ?? desktop
                : desktop;
        }
        if (target is not null)
        {
            try
            {
                NotifyWindows?.Invoke("desktop.placeRequested", new
                {
                    process = managed.Id,
                    desktop = target,
                    sessionManagerId = managed.Model.SessionManagerId,
                    command = managed.Model.Command,
                    args = Array.Empty<string>(),
                    title = open.Title,
                    focus,
                });
            }
            catch (Exception ex) { ServerLog.Log($"action: place request failed ({ex.GetType().Name})"); }
        }
        ServerLog.Log($"action: opened process={managed.Id} placement={open.Placement} desktop={target ?? "(unplaced)"}");
        return (managed.Id, target);
    }

    private async Task<ManagedProcess> SpawnUnheldAsync(IReadOnlyList<string> argv, string cwd, IReadOnlyDictionary<string, string>? env,
        string? title, CancellationToken ct)
    {
        var command = argv.Count > 0 ? argv[0] : ShellResolver.GetDefaultShell();
        var args = argv.Skip(1).ToArray();
        ManagedProcess managed;
        if (SpawnActionOverride is { } fake) managed = await fake(argv, cwd, env, ct).ConfigureAwait(false);
        else
        {
            // Any live session manager of this daemon: it runs as the daemon's user wherever it starts.
            var sm = _sessionManagers.Values.OrderBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault()
                ?? throw new InvalidOperationException("no-session");
            var number = _panes.Allocate();
            managed = await sm.SpawnProcessAsync(command, args, 120, 32, OnProcessExited, ct, usePty: true, cwdOverride: cwd,
                extraEnv: env, tmuxPane: PaneRegistry.PaneId(number)).ConfigureAwait(false);
            _panes.Bind(managed.Id, number, window: number, title: title, cwd: cwd);
        }
        managed.LaunchCwd = cwd;
        _processIndex.TryAdd(managed.Id, managed);
        WireIndexed(managed);
        _operations?.Begin("process", managed.Id, managed.Model.SessionManagerId, command, cwd);
        ReadRepo(cwd);
        managed.AttachAndStartReading(null);
        NudgeActivity();
        return managed;
    }

    /// <summary>Whether this daemon has a session manager to start an action's terminals in.</summary>
    internal bool CanStartActions => !_sessionManagers.IsEmpty || SpawnActionOverride is not null;

    /// <summary>What a terminal's screen shows now, for a failure its command did not explain.</summary>
    internal string? ScreenTailOf(string processId) =>
        _processIndex.TryGetValue(processId, out var m) ? m.Preview() : null;
}
