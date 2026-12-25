using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The open tasks worktrack keeps for this host's projects: one cached read per repository and one for the list of
/// workspaces, however many windows and agents ask. A project's workspaces are those that name its repository, compared as
/// project keys are. Read-only. A failed read keeps the tasks of the last good one, with its time (<see cref="TrackedTasks"/>).
/// </summary>
internal sealed class WorktrackTasks
{
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    /// <summary>Workspaces come and go rarely; a refresh reads them again.</summary>
    internal static readonly TimeSpan WorkspacesFresh = TimeSpan.FromMinutes(5);
    internal const int MaxShown = 200;
    internal const int MaxRepos = GitHubRepos.MaxRepos;
    internal const int PageSize = 100;
    /// <summary>How far one read goes. What lies beyond it is said (<see cref="TrackedTasks.More"/>), not dropped in silence.</summary>
    internal const int MaxPages = 20;
    /// <summary>How long one read goes on asking for further pages of a workspace.</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(60);
    /// <summary>How long an asker waits for a read. The read goes on, and its answer is kept for the next.</summary>
    internal static readonly TimeSpan AskerWaits = TimeSpan.FromSeconds(5);
    internal const int MaxTitleChars = 300;
    /// <summary>A read is a program of its own: a window showing every project must not start one for each at once.</summary>
    internal const int MaxReads = 4;

    /// <summary>Not a state anyone is told: a read stopped by its own limits.</summary>
    private const string BeyondLimits = "more";

    private static readonly string[] Open = ["doing", "blocked", "todo", "backlog"];
    private static readonly string[] Priorities = ["critical", "high", "medium", "low"];

    private readonly IWorktrackCli _cli;
    private readonly TimeProvider _time;
    private readonly SharedRead<Workspaces> _workspaces;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Repo> _repos = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reads = new(MaxReads, MaxReads);
    /// <summary>When a workspace on the list turned out to be lost: a list read before that is not used again.</summary>
    private DateTimeOffset? _listOutdatedAt;

    /// <summary>The workspaces this login may read, or the state that kept them from being read.</summary>
    private sealed record Workspaces(IReadOnlyList<(string Name, string Address)> List, string State, DateTimeOffset TriedAt);

    private sealed record Held(TrackedTasks Tasks, DateTimeOffset TriedAt);

    private sealed class Repo
    {
        public required SharedRead<Held> Read { get; init; }
        /// <summary>Written only by the one read that runs.</summary>
        public Held? Last { get; set; }
        public DateTimeOffset AskedAt { get; set; }
    }

    public WorktrackTasks(IWorktrackCli cli, TimeProvider? time = null)
    {
        _cli = cli;
        _time = time ?? TimeProvider.System;
        _workspaces = new SharedRead<Workspaces>(_ => ReadWorkspacesAsync(),
            w => Younger(w.TriedAt, w.State == TrackedTaskStates.Ok ? WorkspacesFresh : Fresh) && !Outdated(w));
    }

    private bool Outdated(Workspaces list) { lock (_gate) return _listOutdatedAt is { } at && list.TriedAt <= at; }

    /// <summary>Answers within <see cref="AskerWaits"/>: a slow server must not hold back what else the project shows.</summary>
    public async Task<TrackedTasks> GetAsync(string? origin, bool refresh, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(origin)) return NoAddress;
        var repo = RepoOf(origin);
        var read = repo.Read.GetAsync(refresh, ct);
        try { return (await read.WaitAsync(AskerWaits, _time, ct).ConfigureAwait(false)).Tasks; }
        catch (TimeoutException) when (!read.IsCompleted) { return Failed(repo.Last, TrackedTaskStates.Reading).Tasks; }
    }

    /// <summary>As <see cref="GetAsync"/>, for one who can wait until the read has ended.</summary>
    internal Task ReadAsync(string origin, bool refresh, CancellationToken ct) => RepoOf(origin).Read.GetAsync(refresh, ct);

    /// <summary>The last answer about a repository's tasks, however old and without asking worktrack; null when they were never read. The same object until another read ends.</summary>
    internal TrackedTasks? Peek(string? origin) => string.IsNullOrEmpty(origin) ? NoAddress : LastOf(origin)?.Tasks;

    /// <summary>Whether the last read of a repository's tasks was tried this long ago, or never; false without an address.</summary>
    internal bool IsOlder(string? origin, TimeSpan than) => !string.IsNullOrEmpty(origin) && (LastOf(origin) is not { } last || !Younger(last.TriedAt, than));

    private Held? LastOf(string origin) { lock (_gate) return _repos.TryGetValue(origin, out var repo) ? repo.Last : null; }

    private Repo RepoOf(string origin)
    {
        lock (_gate)
        {
            if (!_repos.TryGetValue(origin, out var repo))
            {
                if (_repos.Count >= MaxRepos)
                    foreach (var old in _repos.Where(r => !r.Value.Read.Busy).OrderBy(r => r.Value.AskedAt).Take(MaxRepos / 4).ToList())
                        _repos.Remove(old.Key);
                Repo made = null!;
                made = new Repo { Read = new SharedRead<Held>(forced => ReadAsync(origin, made, forced), h => Younger(h.TriedAt, Fresh)) };
                _repos[origin] = repo = made;
            }
            repo.AskedAt = _time.GetUtcNow();
            return repo;
        }
    }

    private async Task<Held> ReadAsync(string origin, Repo repo, bool forced)
    {
        try
        {
            var workspaces = await _workspaces.GetAsync(forced, CancellationToken.None).ConfigureAwait(false);
            if (workspaces.State != TrackedTaskStates.Ok) return repo.Last = Failed(repo.Last, workspaces.State);
            var mine = workspaces.List.Where(w => string.Equals(w.Address, AddressOf(origin), StringComparison.OrdinalIgnoreCase)).Select(w => w.Name).ToList();
            // Tasks of a workspace that is gone are not this project's any more: nothing is kept.
            if (mine.Count == 0) return repo.Last = new Held(Without(TrackedTaskStates.NoWorkspace), _time.GetUtcNow());
            await _reads.WaitAsync().ConfigureAwait(false);
            try { return repo.Last = await ReadTasksAsync(mine, repo.Last).ConfigureAwait(false); }
            finally { _reads.Release(); }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"project work: reading worktrack failed ({ex.GetType().Name})");
            return repo.Last = Failed(repo.Last, TrackedTaskStates.Error);
        }
    }

    private async Task<Workspaces> ReadWorkspacesAsync()
    {
        var answer = await _cli.CallAsync("workspace_list", "{}", CancellationToken.None).ConfigureAwait(false);
        using var read = Parse(answer, out var state);
        if (read is null) return new Workspaces([], state, _time.GetUtcNow());
        if (read.RootElement.ValueKind != JsonValueKind.Array) return new Workspaces([], TrackedTaskStates.Error, _time.GetUtcNow());
        var list = new List<(string, string)>();
        foreach (var w in read.RootElement.EnumerateArray())
            if (Text(w, "name") is { Length: > 0 } name && Text(w, "repoRemote") is { Length: > 0 } remote)
                list.Add((name, AddressOf(RepoUrlNormalizer.Normalize(remote))));
        return new Workspaces(list, TrackedTaskStates.Ok, _time.GetUtcNow());
    }

    private async Task<Held> ReadTasksAsync(IReadOnlyList<string> workspaces, Held? last)
    {
        // The time the read began: a change during it may be missing from it.
        var began = _time.GetUtcNow();
        var web = _cli.Web;
        var tasks = new Dictionary<string, TrackedTask>(StringComparer.Ordinal);
        var read = new List<string>();
        var more = false;
        foreach (var workspace in workspaces)
        {
            var pages = 0;
            // Null when all tasks of these statuses were read, else the state that stopped it; "more" when only the limits did.
            async Task<string?> ReadAsync(string[] statuses, bool onlyFirstPage)
            {
                string? after = null;
                while (true)
                {
                    if (pages > 0 && (pages >= MaxPages || _time.GetUtcNow() - began >= ReadBudget)) return BeyondLimits;
                    pages++;
                    var arguments = JsonSerializer.Serialize(after is null
                        ? new { workspace, status = statuses, limit = PageSize }
                        : (object)new { workspace, status = statuses, limit = PageSize, after });
                    var answer = await _cli.CallAsync("task_search", arguments, CancellationToken.None).ConfigureAwait(false);
                    using var page = Parse(answer, out var state);
                    if (page is null) return state;
                    if (page.RootElement.ValueKind != JsonValueKind.Object || !page.RootElement.TryGetProperty("tasks", out var found)
                        || found.ValueKind != JsonValueKind.Array) return TrackedTaskStates.Error;
                    var unusable = 0;
                    foreach (var t in found.EnumerateArray())
                        // A task that changed its status between two pages is one task.
                        if (TaskOf(t, workspace, web) is { } task) tasks[task.Id] = task;
                        else unusable++;
                    if (unusable > 0) ServerLog.Log($"project work: left out {unusable} worktrack task(s) that could not be read");
                    var next = Text(page.RootElement, "next");
                    if (next is null || next == after) return null;
                    if (onlyFirstPage) return BeyondLimits;
                    after = next;
                }
            }

            var stopped = await ReadAsync(Open, onlyFirstPage: true).ConfigureAwait(false);
            // Worktrack lists the oldest first. When one page does not hold them all, what is under way is read before what
            // waits, so that the limits cut off the least urgent.
            if (stopped == BeyondLimits)
                foreach (var status in Open)
                    if ((stopped = await ReadAsync([status], onlyFirstPage: false).ConfigureAwait(false)) is not null) break;
            if (stopped == TrackedTaskStates.NoWorkspace)
            {
                // Lost since the list was read. The project's other workspaces still count, and the list is read again.
                foreach (var gone in tasks.Values.Where(t => t.Workspace == workspace).ToList()) tasks.Remove(gone.Id);
                lock (_gate) _listOutdatedAt = _time.GetUtcNow();
                continue;
            }
            if (stopped is not null and not BeyondLimits) return Failed(last, stopped);
            more |= stopped is not null;
            read.Add(workspace);
        }
        if (read.Count == 0) return new Held(Without(TrackedTaskStates.NoWorkspace), _time.GetUtcNow());
        // A repository can have an old, empty workspace beside the one in use: only those with open tasks are named.
        var holding = read.Where(w => tasks.Values.Any(t => t.Workspace == w)).ToList();
        var counts = Open.ToDictionary(s => s, s => tasks.Values.Count(t => t.Status == s));
        // A task without a readable time is not the oldest.
        var shown = tasks.Values.OrderBy(t => Array.IndexOf(Open, t.Status)).ThenBy(t => Rank(t.Priority))
            .ThenBy(t => t.CreatedAt == 0 ? long.MaxValue : t.CreatedAt).ThenBy(t => t.Id, StringComparer.Ordinal).Take(MaxShown).ToList();
        return new Held(new TrackedTasks(TrackedTaskStates.Ok, ReadAt: began.ToUnixTimeMilliseconds(), Total: tasks.Count, More: more)
        {
            Workspaces = holding.Count > 0 ? holding : read, Counts = counts, Tasks = shown,
        }, _time.GetUtcNow());
    }

    /// <summary>One address for a repository that has several on GitHub (<see cref="GitHubRepos.Parse"/>).</summary>
    private static string AddressOf(string origin) => GitHubRepos.Parse(origin) is { Host: "github.com" } github ? $"{github.Host}/{github.Full}" : origin;

    private static int Rank(string? priority) => Array.IndexOf(Priorities, priority) is >= 0 and var rank ? rank : Priorities.Length;

    private static TrackedTask? TaskOf(JsonElement t, string workspace, string? web)
    {
        if (Text(t, "id") is not { Length: > 0 and <= 100 } id || Text(t, "title") is not { } title || Text(t, "status") is not { } status) return null;
        // An answer to another question than the one asked is not shown as this project's work.
        if (!Open.Contains(status) || Text(t, "workspace") is { } at && at != workspace) return null;
        return new TrackedTask(id, workspace, title.Length > MaxTitleChars ? title[..(MaxTitleChars - 1)] + "…" : title, status,
            Text(t, "priority") is { } p && Priorities.Contains(p) ? p : null, Text(t, "size"), Text(t, "parentId"),
            Time(t, "createdAt"), Time(t, "updatedAt"), web is null ? null : $"{web}/ui/t/{Uri.EscapeDataString(id)}",
            t.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
                ? tags.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(20).ToList() : []);
    }

    private static string? Text(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Time(JsonElement of, string name) =>
        DateTimeOffset.TryParse(Text(of, name), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.ToUnixTimeMilliseconds() : 0;

    /// <summary>
    /// The JSON of an answer that is one, else the state it stands for. <c>worktrack call</c> exits 0 with the result, 1 with
    /// <c>{"problem": {code, message}}</c>, and 3 when this host has no server, login or settings for it.
    /// </summary>
    private static JsonDocument? Parse(CliAnswer? answer, out string state)
    {
        state = TrackedTaskStates.Error;
        if (answer is null) { state = TrackedTaskStates.NotInstalled; return null; }
        if (!answer.Complete) return null;
        if (answer.ExitCode == 3)
        {
            ServerLog.Log("project work: worktrack exited 3, its settings on this host are not complete");
            state = TrackedTaskStates.NotConnected;
            return null;
        }
        JsonDocument read;
        try { read = JsonDocument.Parse(answer.Stdout); }
        catch (JsonException) { return null; }
        if (answer.ExitCode == 0) return read;
        using (read)
            if (read.RootElement.ValueKind == JsonValueKind.Object && read.RootElement.TryGetProperty("problem", out var problem))
                state = Text(problem, "code") switch
                {
                    "unauthorized" => TrackedTaskStates.NotSignedIn,
                    // The workspace went, or this login lost it, after the list was read.
                    "workspace_forbidden" => TrackedTaskStates.NoWorkspace,
                    _ => TrackedTaskStates.Error,
                };
        return null;
    }

    /// <summary>A time that lies ahead is not young: the clock was set back since.</summary>
    private bool Younger(DateTimeOffset at, TimeSpan than) => _time.GetUtcNow() - at is var age && age >= TimeSpan.Zero && age < than;

    private Held Failed(Held? last, string state) =>
        new(last?.Tasks.ReadAt is null || state == TrackedTaskStates.NoWorkspace ? Without(state) : last.Tasks with { State = state, Text = TextOf(state) }, _time.GetUtcNow());

    private static readonly TrackedTasks NoAddress = new(TrackedTaskStates.NoWorkspace, "This project has no repository address to find its tasks by");

    private static TrackedTasks Without(string state) => new(state, TextOf(state));

    private static string TextOf(string state) => state switch
    {
        TrackedTaskStates.NotInstalled => "Worktrack is not on this machine",
        TrackedTaskStates.NotConnected => "Worktrack is on this machine but not set up: its server or login is missing",
        TrackedTaskStates.NotSignedIn => "The worktrack server refused this machine's login",
        TrackedTaskStates.NoWorkspace => "Worktrack has no workspace with this repository's address that this machine may read",
        TrackedTaskStates.Reading => "Worktrack is slow to answer and still being read; ask again shortly",
        _ => "Worktrack could not be read just now",
    };
}
