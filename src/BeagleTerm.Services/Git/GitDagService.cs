using System.Globalization;
using System.Text;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Git DAG/log, stash, reflog, and tag operations.
/// </summary>
public sealed class GitDagService : GitServiceBase
{
    public GitDagService() { }

    public GitDagService(ProcessRunnerDelegate processRunner) : base(processRunner) { }

    /// <summary>
    /// Parses git log output into commit info records.
    /// </summary>
    public async Task<List<GitCommitInfo>> GetLog(
        string dir,
        int count = 50,
        string? path = null,
        string? author = null,
        string? since = null,
        string? until = null,
        string? branch = null,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(branch)) RequireNonOption(branch, nameof(branch));
        var format = $"%H%n%h%n%an%n%ae%n%aI%n%s%n%b%n%P%n%D%n{EndMarker}";
        var args = new List<string> { "log", $"--format={format}", "-n", count.ToString(CultureInfo.InvariantCulture) };

        if (!string.IsNullOrEmpty(author))
            args.Add($"--author={author}");
        if (!string.IsNullOrEmpty(since))
            args.Add($"--since={since}");
        if (!string.IsNullOrEmpty(until))
            args.Add($"--until={until}");
        if (!string.IsNullOrEmpty(branch))
            args.Add(branch);

        if (!string.IsNullOrEmpty(path))
        { args.Add("--"); args.Add(path); }

        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        return ParseLogOutput(result.Stdout);
    }

    /// <summary>
    /// Returns detailed commit information including body and per-file change stats.
    /// Uses git show with --numstat for machine-parseable file stats.
    /// </summary>
    public async Task<(GitCommitInfo? Commit, List<GitCommitFileStat> FileStats)> GetCommitDetail(
        string dir, string hash, CancellationToken ct = default)
    {
        RequireNonOption(hash, nameof(hash));
        // First get the full commit info via GetLog (includes body, parents, refs)
        var commits = await GetLog(dir, 1, branch: hash, ct: ct).ConfigureAwait(false);
        if (commits.Count == 0)
            return (null, []);

        var commit = commits[0];

        // Get per-file stats via --numstat (machine-parseable: insertions\tdeletions\tpath)
        var statResult = await RunGitAsync(["show", "--numstat", "--format=", hash, "--"], dir, ct).ConfigureAwait(false);
        var fileStats = new List<GitCommitFileStat>();

        if (statResult.ExitCode == 0)
        {
            foreach (var line in statResult.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;

                var isBinary = parts[0] == "-" && parts[1] == "-";
                fileStats.Add(new GitCommitFileStat
                {
                    Path = parts[2],
                    Insertions = isBinary ? 0 : int.TryParse(parts[0], out var ins) ? ins : 0,
                    Deletions = isBinary ? 0 : int.TryParse(parts[1], out var del) ? del : 0,
                    IsBinary = isBinary,
                });
            }
        }

        return (commit, fileStats);
    }

    /// <summary>
    /// Returns a DAG of commits for visualization.
    /// </summary>
    public async Task<GitDagResult> GetDag(
        string dir, int count = 100, bool all = false, CancellationToken ct = default)
    {
        var format = $"%H{FieldSep}%h{FieldSep}%s{FieldSep}%an{FieldSep}%aI{FieldSep}%P{FieldSep}%D";
        var args = new List<string> { "log" };
        if (all) args.Add("--all");
        args.Add($"--format={format}");
        args.Add("-n");
        args.Add(count.ToString(CultureInfo.InvariantCulture));

        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            return new GitDagResult();

        return ParseDagOutput(result.Stdout);
    }

    /// <summary>
    /// Lists all stash entries.
    /// </summary>
    public async Task<List<GitStashEntry>> ListStash(
        string dir, CancellationToken ct = default)
    {
        var format = $"%H{FieldSep}%gd{FieldSep}%gs{FieldSep}%aI";
        var result = await RunGitAsync(["stash", "list", $"--format={format}"], dir, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        return ParseStashListOutput(result.Stdout);
    }

    /// <summary>
    /// Shows the diff for a specific stash entry.
    /// </summary>
    public async Task<GitDiffResult> ShowStash(
        string dir, int index, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["stash", "show", "-p", $"stash@{{{index}}}"], dir, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new GitDiffResult
            {
                Stats = new GitDiffStats { FilesChanged = 0, Insertions = 0, Deletions = 0 },
            };
        }

        return GitStatusService.ParseDiffOutput(result.Stdout, result.StdoutTruncated);
    }

    /// <summary>
    /// Pushes changes onto the stash stack.
    /// </summary>
    public async Task<GitCommandResult> PushStash(
        string dir,
        string? message = null,
        bool includeUntracked = false,
        CancellationToken ct = default)
    {
        var args = new List<string> { "stash", "push" };
        if (!string.IsNullOrEmpty(message))
        { args.Add("-m"); args.Add(message); }
        if (includeUntracked)
            args.Add("-u");

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Pops a stash entry, applying it and removing it from the stack.
    /// </summary>
    public async Task<GitCommandResult> PopStash(
        string dir, int? index = null, CancellationToken ct = default)
    {
        IReadOnlyList<string> args = index.HasValue ? ["stash", "pop", $"stash@{{{index}}}"] : ["stash", "pop"];
        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops a stash entry without applying it.
    /// </summary>
    public async Task<GitCommandResult> DropStash(
        string dir, int index, CancellationToken ct = default)
    {
        return await RunGitAsync(["stash", "drop", $"stash@{{{index}}}"], dir, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a stash entry without removing it from the stack.
    /// </summary>
    public async Task<GitCommandResult> ApplyStash(
        string dir, int? index = null, CancellationToken ct = default)
    {
        IReadOnlyList<string> args = index.HasValue ? ["stash", "apply", $"stash@{{{index}}}"] : ["stash", "apply"];
        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns recent reflog entries.
    /// </summary>
    public async Task<List<GitReflogEntry>> GetReflog(
        string dir, int count = 50, CancellationToken ct = default)
    {
        var format = $"%H{FieldSep}%h{FieldSep}%gs{FieldSep}%gD{FieldSep}%aI";
        var result = await RunGitAsync(["reflog", $"--format={format}", "-n", count.ToString(CultureInfo.InvariantCulture)], dir, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        return ParseReflogOutput(result.Stdout);
    }

    /// <summary>
    /// Lists tags sorted by creation date (newest first).
    /// </summary>
    public async Task<List<GitTagInfo>> ListTags(
        string dir, CancellationToken ct = default)
    {
        var format = $"%(refname:short){FieldSep}%(objectname){FieldSep}%(*objectname){FieldSep}%(objecttype){FieldSep}%(creatordate:iso-strict){FieldSep}%(taggername){FieldSep}%(taggeremail){FieldSep}%(contents:subject)";
        var result = await RunGitAsync(["tag", "-l", "--sort=-creatordate", $"--format={format}"], dir, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        return ParseTagListOutput(result.Stdout);
    }

    /// <summary>
    /// Creates a lightweight or annotated tag.
    /// </summary>
    public async Task<GitCommandResult> CreateTag(
        string dir,
        string name,
        string? message = null,
        string? hash = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "tag" };
        if (!string.IsNullOrEmpty(message))
        { args.Add("-a"); args.Add("-m"); args.Add(message); }
        args.Add("--");
        args.Add(name);
        if (!string.IsNullOrEmpty(hash))
            args.Add(hash);

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a local tag.
    /// </summary>
    public async Task<GitCommandResult> DeleteTag(
        string dir, string name, CancellationToken ct = default)
    {
        return await RunGitAsync(["tag", "-d", "--", name], dir, ct).ConfigureAwait(false);
    }

    // -- Private parsing methods --

    internal static List<GitCommitInfo> ParseLogOutput(string output)
    {
        var commits = new List<GitCommitInfo>();
        var entries = output.Split(EndMarker, StringSplitOptions.RemoveEmptyEntries);

        foreach (var entry in entries)
        {
            var lines = entry.Split('\n', StringSplitOptions.None);

            // Skip leading empty lines
            var i = 0;
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i]))
                i++;

            if (i + 8 > lines.Length)
                continue;

            var hash = lines[i].Trim();
            var shortHash = lines[i + 1].Trim();
            var authorName = lines[i + 2].Trim();
            var email = lines[i + 3].Trim();
            var dateStr = lines[i + 4].Trim();
            var subject = lines[i + 5].Trim();

            // Body spans from line i+6 to the line before parents (i+N-2)
            var bodyLines = new List<string>();
            var j = i + 6;
            while (j < lines.Length - 2)
            {
                bodyLines.Add(lines[j]);
                j++;
            }

            var body = string.Join('\n', bodyLines).Trim();
            var parentsLine = j < lines.Length ? lines[j].Trim() : "";
            var refsLine = j + 1 < lines.Length ? lines[j + 1].Trim() : "";

            if (!DateTime.TryParse(dateStr, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var authorDate))
                continue;

            var parents = string.IsNullOrEmpty(parentsLine)
                ? new List<string>()
                : parentsLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

            var (refs, tags, branches) = ParseRefs(refsLine);

            commits.Add(new GitCommitInfo
            {
                Hash = hash,
                ShortHash = shortHash,
                Author = authorName,
                AuthorEmail = email,
                AuthorDate = authorDate,
                Subject = subject,
                Body = string.IsNullOrEmpty(body) ? null : body,
                Parents = parents,
                Refs = refs,
                Tags = tags,
                Branches = branches,
            });
        }

        return commits;
    }

    internal static (List<string> refs, List<string> tags, List<string> branches) ParseRefs(
        string refsLine)
    {
        var refs = new List<string>();
        var tags = new List<string>();
        var branches = new List<string>();

        if (string.IsNullOrWhiteSpace(refsLine))
            return (refs, tags, branches);

        foreach (var r in refsLine.Split(',', StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrEmpty(r))
                continue;

            refs.Add(r);

            if (r.StartsWith("tag: ", StringComparison.Ordinal))
                tags.Add(r["tag: ".Length..]);
            else if (r != "HEAD" && !r.Contains("->"))
                branches.Add(r);
        }

        return (refs, tags, branches);
    }

    internal static GitDagResult ParseDagOutput(string output)
    {
        var nodes = new List<GitDagNode>();
        var edges = new List<GitDagEdge>();

        // Track which hashes occupy which columns for layout
        var activeColumns = new List<string?>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(FieldSep);
            if (fields.Length < 7)
                continue;

            var hash = fields[0];
            var shortHash = fields[1];
            var subject = fields[2];
            var authorName = fields[3];
            var dateStr = fields[4];
            var parentsStr = fields[5];
            var refsStr = fields[6];

            if (!DateTime.TryParse(dateStr, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var authorDate))
                continue;

            var parents = string.IsNullOrEmpty(parentsStr)
                ? new List<string>()
                : parentsStr.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

            var refs = string.IsNullOrWhiteSpace(refsStr)
                ? new List<string>()
                : refsStr.Split(',', StringSplitOptions.TrimEntries)
                    .Where(r => !string.IsNullOrEmpty(r)).ToList();

            // Assign column: find existing slot or allocate new one
            var column = activeColumns.IndexOf(hash);
            if (column < 0)
            {
                // Find first empty slot or append
                column = activeColumns.IndexOf(null);
                if (column < 0)
                {
                    column = activeColumns.Count;
                    activeColumns.Add(null);
                }
            }

            // Current node occupies this column; clear it for parent assignment
            activeColumns[column] = null;

            // Assign parents to columns
            for (var p = 0; p < parents.Count; p++)
            {
                var parentHash = parents[p];
                edges.Add(new GitDagEdge { From = hash, To = parentHash });

                if (p == 0)
                {
                    // First parent takes this column
                    activeColumns[column] = parentHash;
                }
                else
                {
                    // Secondary parents get new or empty columns
                    var slot = activeColumns.IndexOf(null);
                    if (slot < 0)
                    {
                        slot = activeColumns.Count;
                        activeColumns.Add(null);
                    }
                    activeColumns[slot] = parentHash;
                }
            }

            nodes.Add(new GitDagNode
            {
                Hash = hash,
                ShortHash = shortHash,
                Subject = subject,
                Author = authorName,
                AuthorDate = authorDate,
                Parents = parents,
                Refs = refs,
                Column = column,
            });
        }

        // Trim trailing null columns for MaxColumns calculation
        var maxColumns = 0;
        for (var c = activeColumns.Count - 1; c >= 0; c--)
        {
            if (activeColumns[c] is not null || nodes.Any(n => n.Column == c))
            {
                maxColumns = c + 1;
                break;
            }
        }

        // Also account for nodes that were placed
        if (nodes.Count > 0)
            maxColumns = Math.Max(maxColumns, nodes.Max(n => n.Column) + 1);

        return new GitDagResult
        {
            Nodes = nodes,
            Edges = edges,
            MaxColumns = maxColumns,
        };
    }

    internal static List<GitStashEntry> ParseStashListOutput(string output)
    {
        var entries = new List<GitStashEntry>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(FieldSep);
            if (fields.Length < 4)
                continue;

            var hash = fields[0];
            var stashRef = fields[1]; // e.g. stash@{0}
            var subject = fields[2];
            var dateStr = fields[3];

            // Parse index from stash@{N}
            var index = 0;
            var braceStart = stashRef.IndexOf('{');
            var braceEnd = stashRef.IndexOf('}');
            if (braceStart >= 0 && braceEnd > braceStart)
            {
                int.TryParse(stashRef[(braceStart + 1)..braceEnd],
                    CultureInfo.InvariantCulture, out index);
            }

            // Extract branch from subject: "On <branch>: <message>" or "WIP on <branch>: <hash> <message>"
            var branch = "";
            var message = subject;
            var onIndex = subject.IndexOf("On ", StringComparison.Ordinal);
            if (onIndex >= 0)
            {
                var rest = subject[(onIndex + 3)..];
                var colonIndex = rest.IndexOf(':');
                if (colonIndex >= 0)
                {
                    branch = rest[..colonIndex];
                    message = rest[(colonIndex + 1)..].TrimStart();
                }
            }

            if (!DateTime.TryParse(dateStr, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var date))
                continue;

            entries.Add(new GitStashEntry
            {
                Index = index,
                Message = message,
                Branch = branch,
                Date = date,
                Hash = hash,
            });
        }

        return entries;
    }

    internal static List<GitReflogEntry> ParseReflogOutput(string output)
    {
        var entries = new List<GitReflogEntry>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(FieldSep);
            if (fields.Length < 5)
                continue;

            var hash = fields[0];
            var shortHash = fields[1];
            var subject = fields[2];  // %gs gives e.g. "commit: fix bug" or "checkout: moving from X to Y"
            var refName = fields[3];  // %gD gives e.g. "HEAD@{0}"
            var dateStr = fields[4];

            // Split subject into action and message on first colon
            var action = subject;
            var message = subject;
            var colonIndex = subject.IndexOf(':');
            if (colonIndex >= 0)
            {
                action = subject[..colonIndex].Trim();
                message = subject[(colonIndex + 1)..].Trim();
            }

            if (!DateTime.TryParse(dateStr, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var date))
                continue;

            entries.Add(new GitReflogEntry
            {
                Hash = hash,
                ShortHash = shortHash,
                Action = action,
                Message = message,
                Date = date,
                Ref = string.IsNullOrEmpty(refName) ? null : refName,
            });
        }

        return entries;
    }

    internal static List<GitTagInfo> ParseTagListOutput(string output)
    {
        var tags = new List<GitTagInfo>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(FieldSep);
            if (fields.Length < 8)
                continue;

            var name = fields[0];
            var objectHash = fields[1];
            var derefHash = fields[2];    // non-empty for annotated tags (points to tagged commit)
            var objectType = fields[3];
            var dateStr = fields[4];
            var tagger = fields[5];
            var taggerEmail = fields[6].Trim('<', '>');
            var tagMessage = fields[7];

            var isAnnotated = objectType == "tag";
            var hash = !string.IsNullOrEmpty(derefHash) ? derefHash : objectHash;

            DateTime? date = DateTime.TryParse(dateStr, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var d) ? d : null;

            tags.Add(new GitTagInfo
            {
                Name = name,
                Hash = hash,
                Tagger = string.IsNullOrEmpty(tagger) ? null : tagger,
                TaggerEmail = string.IsNullOrEmpty(taggerEmail) ? null : taggerEmail,
                Date = date,
                Message = string.IsNullOrEmpty(tagMessage) ? null : tagMessage,
                IsAnnotated = isAnnotated,
                TaggedObjectHash = isAnnotated ? objectHash : null,
            });
        }

        return tags;
    }
}
