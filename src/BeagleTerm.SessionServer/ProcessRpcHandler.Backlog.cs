using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The backlog's start (docs/design/backlog/DESIGN.md §5): an admitted item becomes an ordinary agent terminal on this
/// host — <c>claude "&lt;prompt&gt;"</c> or <c>agy -i "&lt;prompt&gt;"</c> in the item's folder, else its project's checkout —
/// started unheld in one of this daemon's live session managers, as "New terminal here" starts one, so no client's
/// disconnect ends it. It is titled <c>project: title</c> (the rail and the dock lead with the project), tagged
/// <c>backlog:&lt;id&gt;</c>, and, when the item names a desktop, the windows are asked to place it there; otherwise it
/// waits in the dock's Unplaced list and the Projects lens.
///
/// <para>
/// Nothing here is special to the backlog once the terminal runs: its questions reach the user through the same
/// notices, question cards and activity states as any agent's, because it is one.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    internal const string BacklogTagPrefix = "backlog:";

    /// <summary>A terminal of this daemon exited, with its code: the backlog finishes the item that started it.</summary>
    internal Action<string, int>? ExitObserved { get; set; }

    /// <summary>Test seam: the spawn itself.</summary>
    internal Func<string, string[], string, CancellationToken, Task<ManagedProcess>>? SpawnBacklogOverride { get; set; }

    /// <summary>A live terminal's activity in the shared vocabulary; null when gone or unknown.</summary>
    internal string? ActivityStateOf(string processId)
    {
        if (!TryGetLiveProcess(processId, out var p)) return null;
        try
        {
            return p.CurrentActivity(DateTime.UtcNow)?.State switch
            {
                ActivityClassifier.NeedsInput => "needs-input",
                ActivityClassifier.Working => "working",
                ActivityClassifier.Idle => "ready",
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Why a live terminal is where it is, in <see cref="ActivityWhy"/>'s words: the same answer its tile, the dock and
    /// the project view get. Null when it is gone or there is nothing to say.
    /// </summary>
    internal ActivityWhy.Why? BacklogWhyOf(string processId)
    {
        if (!TryGetLiveProcess(processId, out var p)) return null;
        try
        {
            var now = ActivityClock.GetUtcNow().UtcDateTime;
            var verdict = p.CurrentActivity(now);
            return WhyOf(p, verdict, p.QuietOf(verdict, now), now);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Whether a backlog item could be started now: a live session manager to start it in.</summary>
    internal bool CanStartBacklogItem => !_sessionManagers.IsEmpty || SpawnBacklogOverride is not null;

    /// <summary>Starts <paramref name="item"/>'s terminal in <paramref name="cwd"/>, which the backlog decided (its checkout or worktree).</summary>
    internal async Task<BacklogStartResult> StartBacklogItemAsync(BacklogItem item, string title, string cwd, CancellationToken ct)
    {
        if (!Directory.Exists(cwd))
            return BacklogStartResult.Failed("no-folder: the project has no folder on this host", final: true);
        var sm = _sessionManagers.Values.OrderBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
        if (sm is null && SpawnBacklogOverride is null)
            return BacklogStartResult.Waiting(BacklogWaits.NoSession, BacklogService.NoSessionText);

        var (command, args) = BacklogAgents.Argv(item.Agent, item.Prompt);
        ManagedProcess managed;
        try
        {
            if (SpawnBacklogOverride is { } fake) managed = await fake(command, args, cwd, ct).ConfigureAwait(false);
            else
            {
                var number = _panes.Allocate();
                managed = await sm!.SpawnProcessAsync(command, args, 120, 32, OnProcessExited, ct, usePty: true, cwdOverride: cwd,
                    tmuxPane: PaneRegistry.PaneId(number)).ConfigureAwait(false);
                _panes.Bind(managed.Id, number, window: number, title: title, cwd: cwd);
            }
        }
        catch (AgentStandInMissingException ex)
        {
            return BacklogStartResult.Failed($"{ex.Reason}: {ex.Message}", final: true);
        }
        catch (ExecutableNotFoundException)
        {
            return BacklogStartResult.Failed($"agent-not-found: {item.Agent} is not installed on this host", final: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog: spawn of {item.Id} failed ({ex.GetType().Name})");
            return BacklogStartResult.Failed($"spawn-failed: {ex.GetType().Name}");
        }
        managed.LaunchCwd = cwd;
        _processIndex.TryAdd(managed.Id, managed);
        SetInitialTags(managed.Id, [BacklogTagPrefix + item.Id]);
        WireIndexed(managed);
        _operations?.Begin("process", managed.Id, managed.Model.SessionManagerId, command, cwd);
        ReadRepo(cwd);
        ServerLog.Log($"backlog: process.spawn id={managed.Id} sm={managed.Model.SessionManagerId} agent={item.Agent} cwd={cwd}");
        managed.AttachAndStartReading(null);
        NudgeActivity();

        if (item.Desktop is { } desktop)
        {
            try
            {
                NotifyWindows?.Invoke("desktop.placeRequested", new
                {
                    process = managed.Id,
                    desktop,
                    sessionManagerId = managed.Model.SessionManagerId,
                    command,
                    // The prompt is the user's text, not a secret, but it is long: the window shows the title.
                    args = Array.Empty<string>(),
                    title,
                });
            }
            catch (Exception ex) { ServerLog.Log($"backlog: place request failed ({ex.GetType().Name})"); }
        }
        return BacklogStartResult.Started(managed.Id);
    }
}
