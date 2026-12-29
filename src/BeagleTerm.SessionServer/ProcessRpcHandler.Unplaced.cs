using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.unplaced</c>: the live terminals of this daemon that no desktop shows.
///
/// <para>
/// "Background work never fully leaves the UI" (docs/design/process-model §2.5) needs someone to
/// say which work has nowhere to be drawn: a tmux split made while no window held the leader, a
/// terminal started from <c>bctl</c> or a script, a pane whose desktop was shut down by
/// another client. Only this daemon sees all of its processes and all of its own desktops' rows,
/// so the rule is decided here (<see cref="UnplacedRule"/>); a window passes the one fact the
/// daemon cannot see — the process ids it is showing on desktops other hosts own (<c>placed</c>) —
/// and draws the answer in its dock.
/// </para>
///
/// <para>
/// A failed read of the desktop rows is an error, never an empty set: "could not read what the
/// desktops record" must not come back as "nothing is recorded", which would list every terminal.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>
    /// The daemon process ids this daemon's desktops record (process rows and terminal attachments,
    /// detached desktops included); null when the store could not be read.
    /// </summary>
    internal Func<IReadOnlySet<string>?>? RecordedOnDesktops { get; set; }

    /// <summary>
    /// A terminal shown inside something else, never placed alone: a command's own terminal
    /// (<see cref="AdoptCommandTerminal"/>), or an agent's (<see cref="SpawnAgentTerminalAsync"/>), shown in its chat.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _commandTerminals = new(StringComparer.Ordinal);

    /// <summary>
    /// How long a new terminal is given for its window to record it: a spawn's row is written after
    /// the reply, so a poll that lands between the two would list a terminal that is on screen.
    /// </summary>
    internal TimeSpan UnplacedGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The most ids a window may name; a window shows far fewer terminals than this.</summary>
    internal const int MaxPlacedIds = 4096;

    private void RegisterUnplacedMethods()
    {
        Register("process.unplaced", RpcWork.Plumbing, HandleUnplaced);
        Register("process.describeWork", RpcWork.Plumbing, HandleDescribeWork);
    }

    private async Task HandleUnplaced(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var placed = StringArray(request, "placed");
        if (placed.Length > MaxPlacedIds)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"At most {MaxPlacedIds} placed ids", cancellationToken);
            return;
        }

        IReadOnlySet<string>? recorded;
        try { recorded = RecordedOnDesktops is null ? new HashSet<string>() : RecordedOnDesktops(); }
        catch (Exception ex)
        {
            ServerLog.Log($"process.unplaced: desktop read failed: {ex.GetType().Name}");
            recorded = null;
        }
        if (recorded is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                "The desktops could not be read", cancellationToken);
            return;
        }

        TimeSpan GraceFor(string id)
        {
            if (TryGetOwnerClient(id, out var owner) && (owner.IsWindow || owner.IsReturningWindow))
                return UnplacedGrace;

            // A split or new tmux window, also one an agent's client opened, is announced to its opener before the GUI attaches.
            return _panes.TryGet(id, out var pane)
                && (pane.Number != pane.Window || _panes.OpenerOf(pane.Window) is not null)
                && WindowHolder(pane.Window) is not null ? UnplacedGrace : TimeSpan.Zero;
        }

        var now = DateTime.UtcNow;
        var rows = new List<object>();
        var projects = new Dictionary<string, (string Key, string Name, string? Branch)?>(StringComparer.Ordinal);
        foreach (var managed in UnplacedRule.Select(LiveProcesses(), recorded, placed, id => _commandTerminals.ContainsKey(id) || IsActionRun(id), now, GraceFor))
        {
            var m = managed.Model;
            var verdict = managed.CurrentActivity(now);
            var name = TerminalNameOf(managed);
            var work = WorkOf(managed);
            rows.Add(new
            {
                processId = m.Id,
                // What it is and how the dock first draws it (WorkKindRule).
                kind = work.Kind,
                view = work.View,
                commandKey = work.Key,
                sessionManagerId = m.SessionManagerId,
                command = m.Command,
                args = m.Args,
                // What every surface calls it (TerminalNaming); the spawn name is spawnName.
                name = name.Name,
                nameSource = name.Source,
                spawnName = m.Name,
                // A pipes process (/claude) has no screen to attach a terminal to.
                usePty = managed.HasScreen,
                state = verdict?.State ?? ActivityClassifier.Unknown,
                evidence = verdict?.Evidence,
                // What it is waiting on, in the words every other surface shows (ActivityWhy).
                why = WhyOf(managed, verdict, managed.QuietOf(verdict, now), now)?.Wire(now),
                // What the user cleared or ignored of its waits (WaitAttention).
                attention = AttentionOf?.Invoke(m.Id)?.Wire(),
                startedAt = m.StartedAt.ToString("O"),
                lastOutputAt = managed.LastOutputAt?.ToString("O"),
                title = _panes.TryGet(m.Id, out var pane) ? pane.Title : null,
                @readonly = ReadonlyFlag(managed),
                // A service's terminal: the window lists it with the services, never as work that runs (docs/features/services.md).
                service = managed.StaysOn,
                // What the window names a terminal by everywhere else (dock-identity.ts): the agent it runs (found in
                // its process tree, so an alias or a wrapper counts), the title its program set, and the project it
                // was started in. Read after CurrentActivity, which refreshes the agent lookup.
                agent = managed.DetectedAgent,
                programTitle = managed.CurrentSurface().Title,
                project = ProjectOfRow(managed.LaunchCwd, projects) is { } project ? new { key = project.Key, name = project.Name, branch = project.Branch } : null,
            });
        }
        await client.WriteResponseAsync(request.Id,
            new { processes = rows, daemonInstanceId = SessionServer.InstanceId }, cancellationToken);
    }
}

/// <summary>Which live processes have nowhere to be drawn. Pure, so the rule is tested without a daemon.</summary>
internal static class UnplacedRule
{
    public static IEnumerable<ManagedProcess> Select(IEnumerable<ManagedProcess> live, IReadOnlySet<string> recorded,
        IReadOnlyCollection<string> placedByWindow, Func<string, bool> isCommandTerminal, DateTime utcNow, Func<string, TimeSpan> graceFor)
    {
        var placed = placedByWindow.Count == 0 ? null : new HashSet<string>(placedByWindow, StringComparer.Ordinal);
        foreach (var managed in live)
        {
            var id = managed.Model.Id;
            if (IsPlaced(id, managed.Model.StartedAt, recorded, placed, isCommandTerminal, utcNow, graceFor(id))) continue;
            yield return managed;
        }
    }

    public static bool IsPlaced(string id, DateTime startedAtUtc, IReadOnlySet<string> recorded,
        IReadOnlySet<string>? placedByWindow, Func<string, bool> isCommandTerminal, DateTime utcNow, TimeSpan grace) =>
        recorded.Contains(id)
        || placedByWindow?.Contains(id) == true
        || isCommandTerminal(id)
        || (grace > TimeSpan.Zero && utcNow - startedAtUtc < grace);
}
