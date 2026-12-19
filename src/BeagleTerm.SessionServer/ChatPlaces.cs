using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A working tree's state at a glance: changed entries, untracked files, and the commits ahead of and behind its
/// upstream (null: no upstream, or a detached HEAD — "not known", never zero). Read by <c>git status</c>, never by a
/// fetch: "behind" is behind what this clone last heard of its remote.
/// </summary>
internal sealed record ChatGitSummary(int Dirty, int Untracked, int? Ahead, int? Behind);

/// <summary>
/// WHERE an agent chat works (docs/design/agent-chat-improvements.md §6.3): the agent's known workspace — the cwd an
/// ACP agent was started in (the one <c>session/new</c> / <c>session/load</c> named), or a <c>/claude</c> process's
/// own directory — and what that directory is: the repository's working tree, the project it belongs to, the branch,
/// whether it is a linked worktree or a detached HEAD, else a folder label. <see cref="Git"/> null is UNKNOWN (off,
/// over budget, not yet read, or a read that failed) and a client shows it as unknown, never as clean.
/// </summary>
internal sealed record ChatPlace(
    string Cwd,
    string? Root,
    string? Project,
    string? ProjectKey,
    string? Folder,
    string? Branch,
    bool IsLinkedWorktree,
    bool Detached,
    ChatGitSummary? Git)
{
    /// <summary>
    /// The wire shape every client reads: <c>{cwd, root?, project?, projectKey?, folder?, branch?, isLinkedWorktree,
    /// detached, git?: {dirty, untracked, ahead?, behind?}}</c>.
    /// </summary>
    internal object Wire() => new
    {
        cwd = Cwd,
        root = Root,
        project = Project,
        projectKey = ProjectKey,
        folder = Folder,
        branch = Branch,
        isLinkedWorktree = IsLinkedWorktree,
        detached = Detached,
        git = Git is { } g ? new { dirty = g.Dirty, untracked = g.Untracked, ahead = g.Ahead, behind = g.Behind } : null,
    };
}

/// <summary>
/// The daemon's one answer to "where does this chat work, and in what state is it". Both chat surfaces ask it (ACP by
/// the journaled cwd, <c>/claude</c> by its process's cwd); clients render what it says and decide nothing.
///
/// <para>
/// The repository facts come from <see cref="RepoIdentityResolver"/> (file reads, no process). The git summary is the
/// only part that runs <c>git</c>: <c>git --no-optional-locks status --porcelain=v2 --branch</c> in the working
/// tree's ROOT — a directory the daemon derived from the chat's own cwd, never a path a client supplied — parsed by
/// <see cref="GitWorktreeOps.ParseStatusCounts"/>. It is cached per root, shared by every chat in that tree, runs
/// once at a time per root (a second asker joins the run in flight), is reused for <see cref="Reuse"/> after it
/// finishes, and has a time budget (<see cref="DefaultBudget"/>): a status that takes longer is abandoned and the
/// summary is unknown. Never fetches. Read only when asked — at a turn's end, on attach, on an explicit request —
/// never on a tick. <c>BEAGLE_CHAT_GIT=off</c> on a host turns the git half off there; the place is still read.
/// </para>
/// </summary>
internal sealed class ChatPlaces
{
    /// <summary>The per-host switch: <c>off</c> (any case) disables the git summary on this daemon.</summary>
    internal const string GitSwitchVariable = "BEAGLE_CHAT_GIT";

    /// <summary>How long one <c>git status</c> may run before the summary is reported unknown.</summary>
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(1500);

    /// <summary>A finished read is reused for this long: chats ending turns together in one tree run git once.</summary>
    internal static readonly TimeSpan Reuse = TimeSpan.FromSeconds(2);

    /// <summary>Roots remembered; when full the cache is forgotten wholesale (one re-read per root).</summary>
    internal const int MaxRoots = 256;

    private static readonly string[] StatusArgs =
        ["--no-optional-locks", "status", "--porcelain=v2", "--branch", "--untracked-files=normal"];

    private static readonly StringComparer RootComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class Entry
    {
        public ChatGitSummary? Summary;
        public DateTimeOffset ReadAt = DateTimeOffset.MinValue;
        public Task<ChatGitSummary?>? Running;
    }

    private readonly Func<string?, bool, RepoIdentity> _repoOf;
    private readonly Func<string?, TerminalPlace>? _placeOf;
    private readonly Func<IReadOnlyList<string>, string, CancellationToken, Task<GitCommandResult>> _runGit;
    private readonly TimeProvider _time;
    private readonly TimeSpan _budget;
    private readonly Dictionary<string, Entry> _roots = new(RootComparer);
    private readonly object _lock = new();

    /// <param name="repoOf">The repository a directory is in (<c>refresh</c>: read again, not from the cache).</param>
    /// <param name="placeOf">The project and folder label by the terminals' rule; null derives them from the identity.</param>
    /// <param name="runGit">Runs git in a directory; null is the real git (<see cref="GitService"/>).</param>
    /// <param name="gitEnabled">Null reads <see cref="GitSwitchVariable"/>.</param>
    public ChatPlaces(
        Func<string?, bool, RepoIdentity> repoOf,
        Func<string?, TerminalPlace>? placeOf = null,
        Func<IReadOnlyList<string>, string, CancellationToken, Task<GitCommandResult>>? runGit = null,
        TimeProvider? time = null,
        TimeSpan? budget = null,
        bool? gitEnabled = null)
    {
        _repoOf = repoOf;
        _placeOf = placeOf;
        if (runGit is null)
        {
            var git = new GitService();
            runGit = (args, dir, ct) => git.RunGitAsync(args, dir, ct);
        }
        _runGit = runGit;
        _time = time ?? TimeProvider.System;
        _budget = budget ?? DefaultBudget;
        GitEnabled = gitEnabled ?? !IsSwitchedOff(Environment.GetEnvironmentVariable(GitSwitchVariable));
    }

    /// <summary>Whether the git summary is read on this host (<see cref="GitSwitchVariable"/>).</summary>
    public bool GitEnabled { get; }

    /// <summary>Whether a value of <see cref="GitSwitchVariable"/> turns the summary off.</summary>
    internal static bool IsSwitchedOff(string? value) =>
        string.Equals(value?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The place NOW, without running git: the repository facts and the last summary read for its root (null when
    /// none was). What a reply that must not wait carries; <see cref="RefreshAsync"/> follows it.
    /// </summary>
    public ChatPlace? Peek(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        var identity = RepoOf(cwd, refresh: false);
        ChatGitSummary? git = null;
        if (GitEnabled && RootOf(identity) is { } root)
        {
            lock (_lock)
            {
                if (_roots.TryGetValue(root, out var e)) git = e.Summary;
            }
        }
        return Build(cwd, identity, git);
    }

    /// <summary>
    /// The place read again: the repository facts from disk and the git summary from a run of <c>git status</c>
    /// (joined, or reused when one finished within <see cref="Reuse"/>). Never throws for git: a failed or slow read
    /// is a null summary.
    /// </summary>
    public async Task<ChatPlace?> RefreshAsync(string? cwd, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        var identity = RepoOf(cwd, refresh: true);
        ChatGitSummary? git = null;
        if (GitEnabled && RootOf(identity) is { } root)
            git = await GitOf(root).WaitAsync(ct).ConfigureAwait(false);
        return Build(cwd, identity, git);
    }

    private static string? RootOf(RepoIdentity identity) =>
        identity.State == RepoIdentityStates.Repo && identity.Root is { Length: > 0 } root ? root : null;

    private RepoIdentity RepoOf(string cwd, bool refresh)
    {
        try { return _repoOf(cwd, refresh); }
        catch (Exception ex)
        {
            ServerLog.Log($"chat place: repository read failed ({ex.GetType().Name})");
            return RepoIdentity.Failed;
        }
    }

    private Task<ChatGitSummary?> GitOf(string root)
    {
        lock (_lock)
        {
            if (_roots.TryGetValue(root, out var entry))
            {
                if (entry.Running is { } running) return running;
                if (_time.GetUtcNow() - entry.ReadAt < Reuse) return Task.FromResult(entry.Summary);
            }
            else
            {
                if (_roots.Count >= MaxRoots) _roots.Clear();
                entry = _roots[root] = new Entry();
            }
            var task = ReadAndStoreAsync(root, entry);
            entry.Running = task;
            return task;
        }
    }

    private async Task<ChatGitSummary?> ReadAndStoreAsync(string root, Entry entry)
    {
        // The caller records the run under the lock before this goes on: a runner that answered synchronously would
        // otherwise clear Running before it was set, and leave a finished task standing in for every later read.
        await Task.Yield();
        ChatGitSummary? summary = null;
        try { summary = await ReadGitAsync(root).ConfigureAwait(false); }
        finally
        {
            lock (_lock)
            {
                entry.Summary = summary;
                entry.ReadAt = _time.GetUtcNow();
                entry.Running = null;
            }
        }
        return summary;
    }

    private async Task<ChatGitSummary?> ReadGitAsync(string root)
    {
        using var cts = new CancellationTokenSource(_budget, _time);
        try
        {
            var result = await _runGit(StatusArgs, root, cts.Token).WaitAsync(_budget, _time, CancellationToken.None)
                .ConfigureAwait(false);
            if (result.ExitCode != 0 || result.StdoutTruncated) return null;
            var (dirty, untracked, ahead, behind) = GitWorktreeOps.ParseStatusCounts(result.Stdout);
            return new ChatGitSummary(dirty, untracked, ahead, behind);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // The wait gave up; make sure the git process is told to stop too, before the source is disposed.
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* already done */ }
            ServerLog.Log($"chat place: git status over its {_budget.TotalMilliseconds:F0} ms budget; reported unknown");
            return null;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"chat place: git status failed ({ex.GetType().Name}); reported unknown");
            return null;
        }
    }

    private ChatPlace Build(string cwd, RepoIdentity identity, ChatGitSummary? git)
    {
        TerminalPlace? place = null;
        try { place = _placeOf?.Invoke(cwd); }
        catch (Exception ex) { ServerLog.Log($"chat place: project read failed ({ex.GetType().Name})"); }

        var isRepo = identity.State == RepoIdentityStates.Repo;
        var project = place?.Project ?? (isRepo ? LastSegment(identity.MainRoot ?? identity.Root) : null);
        var projectKey = place?.ProjectKey ?? identity.ProjectKey;
        var folder = project is null ? place?.Folder ?? TerminalPlaceFacts.FolderLabel(cwd, home: null) : null;
        return new ChatPlace(
            cwd,
            isRepo ? identity.Root : null,
            project,
            project is null ? null : projectKey,
            folder,
            isRepo ? identity.Branch : null,
            isRepo && identity.IsLinkedWorktree,
            isRepo && identity.Detached,
            isRepo ? git : null);
    }

    private static string? LastSegment(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        var name = cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
        return name.Length > 0 ? name : null;
    }
}
