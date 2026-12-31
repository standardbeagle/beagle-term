using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>Who has a conversation now: a state of <see cref="ClaudeConversationStates"/>, and the chat or terminal.</summary>
internal readonly record struct ClaudeConversationHolder(string State, string? ProcessId);

/// <summary>
/// <c>claudeconv.list</c>: the Claude Code conversations of one project on this host, its worktrees' and removed worktrees'
/// included, newest first, a page at a time.
///
/// <para>
/// A project folder of Claude Code is named after the folder it is for, in a way two folders can share, so its name only makes
/// it a candidate: what counts is the folder the conversation itself recorded. Files are ordered by their time alone, and only
/// those of the page are opened, at both ends (<see cref="ClaudeConversationFile"/>).
/// </para>
/// </summary>
internal sealed class ClaudeConversationList : CapabilityHandler
{
    internal const int DefaultLimit = 30;
    internal const int MaxLimit = 100;
    internal const int MaxQueryChars = 200;
    /// <summary>Files opened for one page: a search that finds little answers with what it has and goes on at the cursor.</summary>
    internal const int MaxReads = 300;
    private const int MaxCached = 4000;
    /// <summary>Claude Code cuts a longer name and adds a hash.</summary>
    private const int MaxEncodedChars = 200;

    public override string CapabilityId => CapabilityIds.ClaudeConversations;

    public ClaudeConversationList()
    {
        Register(ClaudeConversationMethods.List, RpcWork.Plumbing, HandleList);
        Register(ClaudeConversationMethods.Preview, RpcWork.Plumbing, HandlePreview);
        Register(ClaudeConversationMethods.Rename, RpcWork.Plumbing, HandleRename);
    }

    /// <summary>Where the projects directory is; a test seam (never an env var in a test).</summary>
    internal Func<string> ProjectsRoot { get; init; } = ClaudeSessionDirectory.DefaultProjectsRoot;
    internal required ClaudeConversationLinks Links { get; init; }
    /// <summary>Who has a conversation now, or null.</summary>
    internal required Func<string, ClaudeConversationHolder?> HolderOf { get; init; }

    private readonly ConcurrentDictionary<string, (long Ticks, long Length, ClaudeConversationFacts? Facts)> _read = new(StringComparer.Ordinal);

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        ClaudeConversationListRequest? asked;
        try { asked = request.Params?.Deserialize<ClaudeConversationListRequest>(); }
        catch (JsonException) { asked = null; }
        if (asked is not { Cwd: { Length: > 0 } cwd } || !Path.IsPathFullyQualified(cwd))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing or invalid 'cwd' parameter", ct);
            return;
        }
        if (asked.Query?.Length > MaxQueryChars)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"A search has at most {MaxQueryChars} characters", ct);
            return;
        }
        if (asked.Cursor is not null && Position.Parse(asked.Cursor) is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid 'cursor' parameter", ct);
            return;
        }
        try
        {
            await client.WriteResponseAsync(request.Id, await PageAsync(asked, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ClaudeConversationMethods.List, ex, ct);
        }
    }

    private const string NoSuchConversation = "This computer has no such Claude conversation.";

    private async Task HandlePreview(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (request.GetStringParam("id") is not { } id || !ClaudeTurnTail.IsUuid(id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing or invalid 'id' parameter", ct);
            return;
        }
        try
        {
            var preview = await Task.Run(() => Find(id) is { } found ? ClaudeConversationFile.Preview(found.File) : null, ct);
            if (preview is null) await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, NoSuchConversation, ct);
            else await client.WriteResponseAsync(request.Id, preview, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ClaudeConversationMethods.Preview, ex, ct);
        }
    }

    private async Task HandleRename(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var name = request.GetStringParam("name");
        if (request.GetStringParam("id") is not { } id || !ClaudeTurnTail.IsUuid(id)
            || request.GetStringParam("cwd") is not { } cwd || !Path.IsPathFullyQualified(cwd) || name?.Length > ClaudeConversationFile.MaxTitleChars)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing or invalid parameter", ct);
            return;
        }
        try
        {
            if (await RenameAsync(new(cwd, id.ToLowerInvariant(), name), ct) is { } renamed) await client.WriteResponseAsync(request.Id, renamed, ct);
            else await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, NoSuchConversation, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ClaudeConversationMethods.Rename, ex, ct);
        }
    }

    /// <summary>Null: this host has no such conversation in that project.</summary>
    internal async Task<ClaudeConversationRenamed?> RenameAsync(ClaudeConversationRenameRequest asked, CancellationToken ct)
    {
        if (await Task.Run(() => Find(asked.Id), ct).ConfigureAwait(false) is not { } found) return null;
        var link = Links.Get(asked.Id);
        if (link is null)
        {
            // The name is kept with the project it is listed in, also for when its own folder is gone.
            var project = await ProjectAsync(asked.Cwd, ct).ConfigureAwait(false);
            if (!project.Holds(found.Facts.Cwd)) return null;
            link = new ClaudeConversationLink(asked.Id, found.Cwd, project.Main);
        }
        link = link with { Name = ClaudeConversationFile.OneLine(asked.Name) };
        await Links.SaveAsync(link).ConfigureAwait(false);
        return new(link.Name ?? found.Facts.Title, link.Name is not null);
    }

    internal async Task<ClaudeConversationPage> PageAsync(ClaudeConversationListRequest asked, CancellationToken ct)
    {
        var project = await ProjectAsync(asked.Cwd, ct).ConfigureAwait(false);
        return await Task.Run(() => Page(project, asked, ct), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The file, the folder it goes on in and the project of <paramref name="id"/>, or null when this host has no such
    /// conversation, or nothing was ever said in it.
    /// </summary>
    internal (string File, string Cwd, ClaudeConversationFacts Facts)? Find(string id)
    {
        if (ClaudeSessionDirectory.Find(ProjectsRoot(), id) is not { } file || FactsOf(file) is not { } facts) return null;
        return (file.FullName, Links.Get(id)?.Cwd ?? facts.Cwd, facts);
    }

    /// <summary>The folders of one project. <paramref name="Removed"/>: how the paths of its removed worktrees begin.</summary>
    internal sealed record Project(string Main, IReadOnlyList<string> Roots, IReadOnlyList<string> Removed)
    {
        public bool Holds(string cwd) => Roots.Any(root => Inside(root, cwd)) || Removed.Any(start => cwd.StartsWith(start, ClaudeSessionDirectory.PathComparison));
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or in it, going by their spelling.</summary>
    internal static bool Inside(string root, string path) =>
        path.StartsWith(root, ClaudeSessionDirectory.PathComparison)
        && (path.Length == root.Length || Path.EndsInDirectorySeparator(root)
            || path[root.Length] == Path.DirectorySeparatorChar || path[root.Length] == Path.AltDirectorySeparatorChar);

    internal async Task<Project> ProjectAsync(string cwd, CancellationToken ct)
    {
        cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var identity = RepoIdentityResolver.Resolve(cwd);
        // A chat's folder may be gone with its worktree: what was noted of it still names the project.
        var main = identity.MainRoot ?? identity.Root
            ?? Links.All().FirstOrDefault(l => string.Equals(l.Cwd, cwd, ClaudeSessionDirectory.PathComparison))?.Checkout ?? cwd;
        var roots = new List<string> { main, Real(main) };
        var removed = new List<string>();
        if (RepoIdentityResolver.Locate(main) is not null)
        {
            roots.AddRange((await RepositoryGit.WorktreesAsync(main, ct).ConfigureAwait(false) ?? []).Select(t => t.Path));
            removed.AddRange(GitBacklogWorktrees.NamesFor(main));
        }
        roots.AddRange(Links.All().Where(l => string.Equals(l.Checkout, main, ClaudeSessionDirectory.PathComparison)).Select(l => l.Root).OfType<string>());
        return new Project(main, [.. roots.Distinct(StringComparer.Ordinal)], removed);
    }

    private sealed record Position(long Ticks, string Id)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Ticks}:{Id}");

        public static Position? Parse(string text)
        {
            var at = text.IndexOf(':');
            return at > 0 && long.TryParse(text.AsSpan(0, at), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && ClaudeTurnTail.IsUuid(text[(at + 1)..]) ? new Position(ticks, text[(at + 1)..]) : null;
        }

        public static int NewestFirst(Position a, Position b)
            => a.Ticks != b.Ticks ? b.Ticks.CompareTo(a.Ticks) : string.CompareOrdinal(a.Id, b.Id);
    }

    /// <summary>A conversation records the folder with its links followed; the window's folder may be named through one.</summary>
    private static string Real(string folder) => Path.TrimEndingDirectorySeparator(ClaudeAccounts.ClaudeHost.RealPath(folder));

    private ClaudeConversationPage Page(Project project, ClaudeConversationListRequest asked, CancellationToken ct)
    {
        var limit = Math.Clamp(asked.Limit ?? DefaultLimit, 1, MaxLimit);
        var words = (asked.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var after = asked.Cursor is { } cursor ? Position.Parse(cursor) : null;
        var files = Files(project, ct);
        var here = asked.Here ? Real(asked.Cwd) : null;
        var items = new List<ClaudeConversation>();
        var reads = 0;
        Position? last = null;
        foreach (var (at, file) in files)
        {
            if (after is not null && Position.NewestFirst(at, after) <= 0) continue;
            if (items.Count == limit || reads == MaxReads) return new(project.Main, items, last?.ToString());
            ct.ThrowIfCancellationRequested();
            last = at;
            reads++;
            if (FactsOf(file) is not { } facts) continue;
            var link = Links.Get(at.Id);
            if (!project.Holds(facts.Cwd) && !(link is not null && string.Equals(link.Checkout, project.Main, ClaudeSessionDirectory.PathComparison))) continue;
            var cwd = link?.Cwd ?? facts.Cwd;
            if (here is not null && !string.Equals(Real(cwd), here, ClaudeSessionDirectory.PathComparison)) continue;
            var branch = facts.Branch ?? link?.Branch;
            if (!words.All(w => facts.Title.Contains(w, StringComparison.OrdinalIgnoreCase) || link?.Name?.Contains(w, StringComparison.OrdinalIgnoreCase) == true || cwd.Contains(w, StringComparison.OrdinalIgnoreCase)
                || branch?.Contains(w, StringComparison.OrdinalIgnoreCase) == true)) continue;
            var holder = HolderOf(at.Id);
            items.Add(new ClaudeConversation(at.Id, link?.Name ?? facts.Title, new DateTime(at.Ticks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
                cwd, Directory.Exists(cwd), branch, holder?.State ?? ClaudeConversationStates.Closed, holder?.ProcessId, link?.Parent, file.Length, link?.Name is not null));
        }
        return new(project.Main, items, null);
    }

    /// <summary>Every conversation file that may be the project's, newest first; none is opened.</summary>
    private List<(Position At, FileInfo File)> Files(Project project, CancellationToken ct)
    {
        var found = new List<(Position At, FileInfo File)>();
        var names = project.Roots.Select(ClaudeSessionDirectory.Encode).ToList();
        var starts = names.Select(n => n.Length > MaxEncodedChars ? n[..MaxEncodedChars] : n + "-")
            .Concat(project.Removed.Select(ClaudeSessionDirectory.Encode).Select(n => n.Length > MaxEncodedChars ? n[..MaxEncodedChars] : n)).ToList();
        try
        {
            var root = new DirectoryInfo(Path.GetFullPath(ProjectsRoot()));
            if (!root.Exists) return found;
            foreach (var folder in root.EnumerateDirectories())
            {
                ct.ThrowIfCancellationRequested();
                if (!names.Contains(folder.Name, StringComparer.OrdinalIgnoreCase)
                    && !starts.Any(s => folder.Name.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
                try
                {
                    // A project directory that is a link could point anywhere: not followed.
                    if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var file in folder.EnumerateFiles("*.jsonl"))
                    {
                        // A subagent's file is no conversation of its own.
                        var id = Path.GetFileNameWithoutExtension(file.Name);
                        if (ClaudeTurnTail.IsUuid(id) && ClaudeSessionDirectory.Contained(root, folder, file))
                            found.Add((new Position(file.LastWriteTimeUtc.Ticks, id), file));
                    }
                }
                catch (Exception ex) when (ClaudeSessionDirectory.IsFilesystemError(ex)) { }
            }
        }
        catch (Exception ex) when (ClaudeSessionDirectory.IsFilesystemError(ex)) { }
        found.Sort((a, b) => Position.NewestFirst(a.At, b.At));
        // One conversation can have a file in two project folders: the newer one is it.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        found.RemoveAll(f => !seen.Add(f.At.Id));
        return found;
    }

    private ClaudeConversationFacts? FactsOf(FileInfo file)
    {
        try
        {
            var (ticks, length) = (file.LastWriteTimeUtc.Ticks, file.Length);
            if (_read.TryGetValue(file.FullName, out var known) && known.Ticks == ticks && known.Length == length) return known.Facts;
            var facts = ClaudeConversationFile.Read(file.FullName, file.Directory!.Name);
            if (_read.Count >= MaxCached) _read.Clear();
            _read[file.FullName] = (ticks, length, facts);
            return facts;
        }
        catch (Exception ex) when (ClaudeSessionDirectory.IsFilesystemError(ex)) { return null; }
    }
}
