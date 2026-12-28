using System.Runtime.CompilerServices;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A terminal's name (docs/design/terminal-names.md): gathered here from what the daemon holds, ordered by
/// <see cref="TerminalNaming"/>, and carried on every record a client reads. <c>process.rename</c> is how a name is
/// chosen — the window's Rename, <c>bctl term rename</c>, MCP <c>terminal_rename</c> — and it is kept on the
/// process (handed over in a live upgrade) and on the desktop rows that show it (kept across a restart).
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The longest name <c>process.rename</c> keeps: a tab's label, not a note.</summary>
    internal const int MaxGivenNameChars = 80;

    /// <summary>Agent conversations' last titles, across restarts (<see cref="TerminalNameMemory"/>); in memory when unwired.</summary>
    internal TerminalNameMemory NameMemory { get; set; } = new(null);

    /// <summary>The names the user gave this daemon's processes on its own desktop rows, by daemon process id; once wired.</summary>
    internal Func<IReadOnlyDictionary<string, string>>? UserNamedOnDesktops { get; set; }

    /// <summary>Told a rename, so the desktop rows showing the terminal take it too (<c>DesktopRpcHandler.NameRowsOf</c>).</summary>
    internal Action<string, string?>? RowsRenamed { get; set; }

    /// <summary>How long a terminal's project read is reused before it is read again (a project can be registered later).</summary>
    internal static readonly TimeSpan PlaceReuse = TimeSpan.FromSeconds(60);

    /// <summary>How long a terminal's live directory is reused before <c>/proc</c> is asked again: an activity push re-reads it.</summary>
    internal static readonly TimeSpan CwdReuse = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the live directory of a terminal that has printed nothing since it was read is reused. A shell moves only
    /// by running something, and running something prints (the prompt, at least), so a silent terminal is where it was.
    /// The read is not cheap everywhere: on Windows it is a process snapshot plus a read of another process's memory,
    /// and every idle terminal was read every 2 s, around the clock, by the activity tick. Bounded all the same.
    /// </summary>
    internal static readonly TimeSpan SilentCwdReuse = TimeSpan.FromSeconds(60);

    private sealed class PlaceBox
    {
        public string? ProjectKey;
        public string? Project;
        public string? Folder;
        public long ReadAt;
        /// <summary>The directory the place was read for: a terminal that moved is read again at once.</summary>
        public string? Cwd;
        public CwdObservation? Observed;
        public long LiveReadAt = long.MinValue;
        /// <summary>The terminal's last output when <see cref="Observed"/> was read: no output since, no move since.</summary>
        public DateTime? OutputAtRead;
        /// <summary>The branch of the project read, read once per project read (<see cref="PlaceWireOf"/>).</summary>
        public string? Branch;
        public bool BranchKnown;
    }

    /// <summary>
    /// Where a terminal is: its foreground program's directory where the host can say (<see cref="ManagedProcess.LiveCwd"/>,
    /// read at most every <see cref="CwdReuse"/>), else where it was started, else what its pane last said. The one
    /// answer the listing, the push and the name read a project from.
    /// </summary>
    /// <summary>
    /// The project key a live terminal works in (its current directory, else where it started), or null for
    /// one outside every project or not live here. What a browser panel's reuse is scoped to (BrowserPanelReuse).
    /// </summary>
    internal string? ProjectKeyOf(string processId) =>
        TryGetLiveProcess(processId, out var managed) && ProjectOfCwd?.Invoke(CurrentCwdOf(managed)) is { } project
            ? project.Key : null;

    internal string? CurrentCwdOf(ManagedProcess managed)
    {
        var observed = ObservationOf(managed);
        return LocalCwdOf(observed, managed);
    }

    /// <summary>
    /// The terminal's place as observed (<see cref="ManagedProcess.ObservePlace"/>), read at most every
    /// <see cref="CwdReuse"/> (<see cref="SilentCwdReuse"/> while it prints nothing and nothing waits to settle).
    /// </summary>
    private CwdObservation? ObservationOf(ManagedProcess managed)
    {
        var box = _places.GetValue(managed, _ => new PlaceBox { ReadAt = long.MinValue });
        var now = Environment.TickCount64;
        lock (box)
        {
            var outputAt = managed.LastOutputAt;
            // Silent means "printed before, and nothing since": a terminal that has never printed has not shown it is
            // idle (a pipe, a program started without a prompt), and a place waiting out its hold must be read again.
            var silent = outputAt is not null && outputAt == box.OutputAtRead && !managed.PlaceUnsettled;
            var reuse = silent ? SilentCwdReuse : CwdReuse;
            if (box.LiveReadAt == long.MinValue || now - box.LiveReadAt >= (long)reuse.TotalMilliseconds)
            {
                box.Observed = managed.ObservePlace(DateTime.UtcNow);
                box.LiveReadAt = now;
                box.OutputAtRead = outputAt;
            }
            return box.Observed;
        }
    }

    /// <summary>
    /// A directory of THIS computer the terminal stands on: the observed one, else where it started, else its pane's.
    /// Null while a transparent program (<c>ssh</c>) is in front — its place is another computer's, or not known, and
    /// the local <c>ssh</c> process's directory is never offered in its stead.
    /// </summary>
    private string? LocalCwdOf(CwdObservation? observed, ManagedProcess managed)
    {
        if (observed is { IsLocal: true, Cwd: { } cwd }) return cwd;
        if (observed is { Source: CwdSources.Remote or CwdSources.Unknown or CwdSources.Pending }) return null;
        if (managed.LaunchCwd is { Length: > 0 } launch) return launch;
        return _panes.TryGet(managed.Model.Id, out var pane) && pane.Cwd is { Length: > 0 } paneCwd ? paneCwd : null;
    }

    /// <summary>The directory facts of a terminal's place for the wire: the observed one, else where it started.</summary>
    private CwdFacts? CwdFactsOf(ManagedProcess managed, CwdObservation? observed)
    {
        var started = managed.LaunchCwd is { Length: > 0 } launch ? launch : null;
        if (observed is not null) return new CwdFacts(observed.Cwd, observed.Source, observed.Host, observed.ObservedAt, started);
        if (started is not null)
            return new CwdFacts(started, CwdSources.Start, null, DateTime.SpecifyKind(managed.Model.StartedAt, DateTimeKind.Utc), started);
        return _panes.TryGet(managed.Model.Id, out var pane) && pane.Cwd is { Length: > 0 } paneCwd
            ? new CwdFacts(paneCwd, CwdSources.Process, null, DateTime.UtcNow, null) : null;
    }

    private readonly ConditionalWeakTable<ManagedProcess, PlaceBox> _places = new();

    /// <summary>The last title of a terminal's agent that was a name, and which agent set it.</summary>
    private sealed class LastTitle
    {
        public string? Agent;
        public string? Title;
    }

    private readonly ConditionalWeakTable<ManagedProcess, LastTitle> _lastTitles = new();

    /// <summary>
    /// Where a terminal's WORK is: the directory a restart of it must start in, and the one rule for it
    /// (<see cref="WorkCwd"/>). Read uncached — it is asked once, when a stop or replace records the terminal.
    /// </summary>
    internal string? WorkCwdOf(ManagedProcess managed)
    {
        string? agent;
        try { agent = managed.DetectedAgent; }
        catch (Exception) { agent = null; }
        var command = managed.Model.Command;
        var spawnedAsAgent = ClaudeResumeArgv.IsClaude(command)
            || (agent is not null && string.Equals(ActivityClassifier.ProgramName(command), agent, StringComparison.OrdinalIgnoreCase));
        string? agentCwd = null;
        if (agent is not null && !spawnedAsAgent && managed.Model.Pid is int root && root > 0)
        {
            try
            {
                if (Shutdown.ShellAgentResume.AgentPid(root, managed.ProcessTable(), agent) is { } agentPid)
                    agentCwd = managed.CwdReader.CwdOf(agentPid);
            }
            catch (Exception ex) { ServerLog.Log($"work cwd: {managed.Id}: the agent's directory was not read ({ex.GetType().Name})"); }
        }
        string? live = null;
        try { live = managed.LiveCwd(); }
        catch (Exception) { live = null; }
        var pane = _panes.TryGet(managed.Model.Id, out var p) ? p.Cwd : null;
        return WorkCwd.Of(spawnedAsAgent, agentCwd, live, managed.LaunchCwd, pane);
    }

    /// <summary>
    /// Where the live terminal <paramref name="processId"/> is now (<see cref="CurrentCwdOf"/>), for a terminal opened
    /// beside it (<c>process.spawn {cwdOf}</c>); null when it is not a live terminal of this daemon.
    /// </summary>
    internal string? BesideCwd(string? processId)
    {
        if (processId is not { Length: > 0 and <= 64 } || !TryGetLiveProcess(processId, out var managed)) return null;
        try { return CurrentCwdOf(managed); }
        catch (Exception) { return null; }
    }

    private void RegisterNameMethods() => Register("process.rename", RpcWork.Plumbing, HandleRename);

    /// <summary>
    /// What a live terminal is called, and where the name came from: the one rule, over the facts this daemon holds.
    /// A real agent title it sees is remembered for its conversation, so a resume is named by it.
    /// </summary>
    /// <param name="place">The project / folder a caller has just read for this terminal (the listing reads each folder
    /// once per call): used, and kept for the pushes after it, instead of reading it again.</param>
    internal TerminalNaming.Result TerminalNameOf(ManagedProcess managed, (string? ProjectKey, string? Project, string? Folder)? place = null)
    {
        var m = managed.Model;
        // The row first: every rename lands there (the window's own, and process.rename's through RowsRenamed), so it
        // is the latest; the process's own name covers a terminal no row of this daemon shows; a pane title last.
        string? given = null;
        if (UserNamedOnDesktops is { } rows)
        {
            try { if (rows().TryGetValue(m.Id, out var rowName)) given = rowName; }
            catch (Exception ex) { ServerLog.Log($"terminal name: desktop read failed ({ex.GetType().Name})"); }
        }
        given ??= managed.GivenName;
        if (given is null && _panes.TryGet(m.Id, out var pane) && pane.Title is { Length: > 0 } paneTitle) given = paneTitle;
        var agent = managed.DetectedAgent;
        var title = managed.CurrentSurface().Title;
        string? key = null;
        string? remembered = null;
        if (agent is not null)
        {
            key = TerminalNameMemory.KeyOf(managed.CurrentResume, [m.Command, .. m.Args]);
            // A mailbox notice the agent titled itself from is no name (MailboxPing.IsPingTitle): the terminal keeps
            // what it was called a moment ago, not "Claude Code · project" and not the notice.
            var box = _lastTitles.GetValue(managed, _ => new LastTitle());
            lock (box)
            {
                if (TerminalNaming.CleanTitle(title, TerminalNaming.ProgramOf(m.Command), agent) is { } clean)
                    (box.Agent, box.Title) = (agent, clean);
                // Only in place of a notice: a title the agent reset itself (a new conversation) is not stood in for.
                remembered = MailboxPing.IsPingTitle(title) && box.Agent == agent ? box.Title : null;
            }
            remembered ??= NameMemory.TitleFor(key);
        }
        var (_, project, folder) = place is { } known ? Remember(managed, known) : PlaceOf(managed);
        var result = TerminalNaming.Resolve(new TerminalNaming.Facts(given, title, remembered, agent, project, folder, m.Command, m.Args,
            managed.ShellTitle, managed.CommandLine));
        // Only the live title is remembered: a remembered one is already there, and a given name is not the agent's.
        if (key is not null && result.Source == TerminalNaming.SourceTitle && TerminalNaming.CleanTitle(title, TerminalNaming.ProgramOf(m.Command), agent) is { } live)
            NameMemory.Remember(key, live);
        return result;
    }

    private (string? ProjectKey, string? Project, string? Folder) Remember(ManagedProcess managed, (string? ProjectKey, string? Project, string? Folder) place)
    {
        var box = _places.GetValue(managed, _ => new PlaceBox { ReadAt = long.MinValue });
        lock (box)
        {
            box.ProjectKey = place.ProjectKey;
            box.Project = place.Project;
            box.Folder = place.Folder;
            box.Cwd = CurrentCwdOfLocked(box, managed);
            box.ReadAt = Environment.TickCount64;
            box.BranchKnown = false;
        }
        return place;
    }

    /// <summary>
    /// The project the terminal is in, as the name read it (key and name), or null: what a push carries so a
    /// window learns it without waiting for a listing (a terminal started after the window's listing is in none).
    /// </summary>
    internal (string Key, string Name)? ProjectOf(ManagedProcess managed) =>
        PlaceOf(managed) is { ProjectKey: { } key, Project: { } name } ? (key, name) : null;

    /// <summary>
    /// Everything a client shows about where the terminal works — project, branch, else folder — from the same read as
    /// its name: what an activity push carries, so a terminal started after a window's listing has its place too.
    /// </summary>
    internal TerminalPlace PlaceWireOf(ManagedProcess managed)
    {
        var (key, project, folder) = PlaceOf(managed);
        string? branch = null;
        if (project is not null && BranchOfCwd is { } branchOf)
        {
            var box = _places.GetValue(managed, _ => new PlaceBox { ReadAt = long.MinValue });
            lock (box)
            {
                if (!box.BranchKnown)
                {
                    try { box.Branch = box.Cwd is { Length: > 0 } cwd ? branchOf(cwd) : null; }
                    catch (Exception ex) { ServerLog.Log($"terminal place: branch read failed ({ex.GetType().Name})"); box.Branch = null; }
                    box.BranchKnown = true;
                }
                branch = box.Branch;
            }
        }
        CwdObservation? observed;
        var box2 = _places.GetValue(managed, _ => new PlaceBox { ReadAt = long.MinValue });
        lock (box2) observed = box2.Observed;
        return new TerminalPlace(key, project, branch, folder, CwdFactsOf(managed, observed));
    }

    /// <summary>The directory facts a listing row carries for <paramref name="managed"/> (<see cref="CwdFactsOf"/>).</summary>
    internal CwdFacts? CwdFactsOf(ManagedProcess managed) => CwdFactsOf(managed, ObservationOf(managed));

    /// <summary>
    /// Where a directory is, by the rule a terminal's place is read by: a PowerShell tab's runspace location
    /// (<see cref="SessionManagerInstance.Cwd"/>, which <c>Set-Location</c> moves) goes through this, so a shell and a
    /// terminal in one repository name it alike. Never throws.
    /// </summary>
    internal TerminalPlace PlaceOfCwd(string? cwd)
    {
        if (cwd is not { Length: > 0 }) return new TerminalPlace(null, null, null, null);
        (string Key, string Name)? project = null;
        string? branch = null;
        try
        {
            // A repository only: resolving a plain folder records it as a project, and a shell visits many folders it
            // never opened anything in. A folder is named by its label instead, as an unregistered one always is.
            if (Repos.Get(cwd).State == RepoIdentityStates.Repo) project = ProjectOfCwd?.Invoke(cwd);
            if (project is not null) branch = BranchOfCwd?.Invoke(cwd);
        }
        catch (Exception ex) { ServerLog.Log($"shell place: project read failed ({ex.GetType().Name})"); }
        return new TerminalPlace(project?.Key, project?.Name, branch,
            project is null ? TerminalPlaceFacts.FolderLabel(cwd, HomeDirectory) : null);
    }

    /// <summary>The cwd <see cref="CurrentCwdOf"/> last answered, under the box's lock (a listing just read it).</summary>
    private string? CurrentCwdOfLocked(PlaceBox box, ManagedProcess managed) => LocalCwdOf(box.Observed, managed);

    /// <summary>
    /// The project the terminal is in now (<see cref="CurrentCwdOf"/>: a repository, a worktree's main repository, or a
    /// folder), else its folder label: read again as soon as the terminal is somewhere else, else once a minute.
    /// </summary>
    private (string? ProjectKey, string? Project, string? Folder) PlaceOf(ManagedProcess managed)
    {
        var cwd = CurrentCwdOf(managed);
        var box = _places.GetValue(managed, _ => new PlaceBox { ReadAt = long.MinValue });
        var now = Environment.TickCount64;
        lock (box)
        {
            if (box.ReadAt != long.MinValue && string.Equals(box.Cwd, cwd, StringComparison.Ordinal)
                && now - box.ReadAt < (long)PlaceReuse.TotalMilliseconds) return (box.ProjectKey, box.Project, box.Folder);
            box.Cwd = cwd;
            (string Key, string Name)? project = null;
            if (ProjectOfCwd is not null && cwd is { Length: > 0 })
            {
                try { project = ProjectOfCwd(cwd); }
                catch (Exception ex) { ServerLog.Log($"terminal name: project read failed ({ex.GetType().Name})"); }
            }
            box.ProjectKey = project?.Key;
            box.Project = project?.Name;
            box.Folder = project is null ? TerminalPlaceFacts.FolderLabel(cwd, HomeDirectory) : null;
            box.ReadAt = now;
            box.BranchKnown = false;
            return (box.ProjectKey, box.Project, box.Folder);
        }
    }

    /// <summary>
    /// <c>process.rename {processId, name}</c> — names a live terminal; a blank name clears the name someone gave it,
    /// so it goes back to the one the daemon makes. Answers <c>{processId, name, nameSource}</c>: what it is called now.
    /// A name shows in consent questions about the terminal, so it is chosen by the user's window, the terminal
    /// itself, or a terminal it is related to (a pane of its session, a proven report-to link) — never by an
    /// unrelated terminal's agent (AGENTS.md §6: <c>not-you</c> / <c>no-identity</c>).
    /// </summary>
    private async Task HandleRename(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId) || !TryGetLiveProcess(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No live terminal with that id",
                new { reason = "not-found" }, ct);
            return;
        }
        var name = request.GetParam("name") is { ValueKind: JsonValueKind.String } n ? n.GetString() : null;
        name = name is null ? null : string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name is { Length: 0 }) name = null;
        if (name is not null && (name.Length > MaxGivenNameChars || name.Any(char.IsControl)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"A name is at most {MaxGivenNameChars} characters, with no control characters", new { reason = "invalid-name" }, ct);
            return;
        }

        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        if (!caller.IsWindow && caller.ProcessId != processId && !IsRelated(caller.ProcessId, processId))
        {
            var refusal = caller.ProcessId is null ? CallerIdentity.NoIdentity : CallerIdentity.NotYou;
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal.Message, new { reason = refusal.Reason }, ct);
            return;
        }

        managed.GivenName = name;
        try { RowsRenamed?.Invoke(processId, name); }
        catch (Exception ex) { ServerLog.Log($"process.rename: desktop rows not updated: {ex.GetType().Name}"); }
        NudgeActivity();
        var now = TerminalNameOf(managed);
        await client.WriteResponseAsync(request.Id, new { processId, name = now.Name, nameSource = now.Source }, ct);
    }
}
