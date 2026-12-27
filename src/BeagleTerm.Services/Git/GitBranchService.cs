using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Git branch, remote, merge, rebase, and cherry-pick operations.
/// </summary>
public sealed class GitBranchService : GitServiceBase
{
    public GitBranchService() { }

    public GitBranchService(ProcessRunnerDelegate processRunner) : base(processRunner) { }

    /// <summary>
    /// Returns branch information.
    /// </summary>
    public async Task<List<GitBranchInfo>> GetBranches(
        string dir, bool all = false, CancellationToken ct = default)
    {
        var format = $"%(HEAD){FieldSep}%(refname:short){FieldSep}%(objectname:short){FieldSep}%(subject){FieldSep}%(committerdate:iso-strict){FieldSep}%(upstream:short){FieldSep}%(upstream:track,nobracket)";
        var args = new List<string> { "branch" };
        if (all) args.Add("-a");
        args.Add($"--format={format}");

        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        var branches = new List<GitBranchInfo>();

        foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(FieldSep);
            if (fields.Length < 5)
                continue;

            var isCurrent = fields[0] == "*";
            var name = fields[1];
            var hash = fields[2];
            var subject = fields[3];
            DateTime? date = DateTime.TryParse(fields[4], CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var d) ? d : null;
            var tracking = fields.Length > 5 && !string.IsNullOrEmpty(fields[5]) ? fields[5] : null;
            var trackInfo = fields.Length > 6 ? fields[6] : "";

            var (aheadCount, behindCount) = ParseTrackInfo(trackInfo);

            branches.Add(new GitBranchInfo
            {
                Name = name,
                IsCurrent = isCurrent,
                IsRemote = name.Contains('/'),
                TrackingBranch = tracking,
                LastCommitHash = hash,
                LastCommitSubject = subject,
                LastCommitDate = date,
                AheadCount = aheadCount,
                BehindCount = behindCount,
            });
        }

        return branches;
    }

    /// <summary>
    /// Returns remote information.
    /// </summary>
    public async Task<List<GitRemoteInfo>> GetRemotes(
        string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["remote", "-v"], dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        var remotes = new Dictionary<string, (string fetch, string push)>();

        foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2)
                continue;

            var name = parts[0];
            var urlAndType = parts[1].Split(' ');
            var url = urlAndType[0];
            var type = urlAndType.Length > 1 ? urlAndType[1].Trim('(', ')') : "";

            if (!remotes.ContainsKey(name))
                remotes[name] = (string.Empty, string.Empty);

            var current = remotes[name];
            if (type == "fetch")
                remotes[name] = (url, current.push);
            else if (type == "push")
                remotes[name] = (current.fetch, url);
        }

        return remotes.Select(kv => new GitRemoteInfo
        {
            Name = kv.Key,
            FetchUrl = kv.Value.fetch,
            PushUrl = kv.Value.push,
        }).ToList();
    }

    /// <summary>
    /// Creates a new branch.
    /// </summary>
    public async Task<GitCommandResult> CreateBranch(
        string dir, string name, string? startPoint = null, CancellationToken ct = default)
    {
        IReadOnlyList<string> args = !string.IsNullOrEmpty(startPoint)
            ? ["branch", "--", name, startPoint]
            : ["branch", "--", name];
        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a branch.
    /// </summary>
    public async Task<GitCommandResult> DeleteBranch(
        string dir, string name, bool force = false, CancellationToken ct = default)
    {
        var flag = force ? "-D" : "-d";
        return await RunGitAsync(["branch", flag, "--", name], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Switches to a branch.
    /// </summary>
    public async Task<GitCommandResult> SwitchBranch(
        string dir, string name, CancellationToken ct = default)
    {
        return await RunGitAsync(["switch", "--", name], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Pushes to a remote.
    /// </summary>
    public async Task<GitCommandResult> Push(
        string dir,
        string? remote = null,
        string? branch = null,
        bool setUpstream = false,
        CancellationToken ct = default)
    {
        ValidateRemote(remote);
        var args = new List<string> { "push" };
        if (setUpstream)
            args.Add("-u");
        if (!string.IsNullOrEmpty(remote) || !string.IsNullOrEmpty(branch)) args.Add("--");
        if (!string.IsNullOrEmpty(remote))
            args.Add(remote);
        if (!string.IsNullOrEmpty(branch))
            args.Add(branch);

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Pulls from a remote.
    /// </summary>
    public async Task<GitCommandResult> Pull(
        string dir,
        string? remote = null,
        string? branch = null,
        bool rebase = false,
        CancellationToken ct = default)
    {
        ValidateRemote(remote);
        if (rebase)
        {
            // What the rebase moves onto is known only once it has been fetched.
            var fetch = new List<string> { "fetch" };
            if (!string.IsNullOrEmpty(remote) || !string.IsNullOrEmpty(branch)) fetch.Add("--");
            if (!string.IsNullOrEmpty(remote)) fetch.Add(remote);
            if (!string.IsNullOrEmpty(branch)) fetch.Add(branch);
            var fetched = await RunGitAsync(fetch, dir, ct).ConfigureAwait(false);
            if (fetched.ExitCode != 0) return fetched;
            if (await new GitOverwriteGuard(RunGitAsync).CheckRebaseAsync(dir, "FETCH_HEAD", ct).ConfigureAwait(false) is { } refused)
                return refused;
        }
        var args = new List<string> { "pull" };
        if (rebase)
            args.Add("--rebase");
        if (!string.IsNullOrEmpty(remote) || !string.IsNullOrEmpty(branch)) args.Add("--");
        if (!string.IsNullOrEmpty(remote))
            args.Add(remote);
        if (!string.IsNullOrEmpty(branch))
            args.Add(branch);

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches from a remote.
    /// </summary>
    public async Task<GitCommandResult> Fetch(
        string dir,
        string? remote = null,
        bool prune = false,
        CancellationToken ct = default)
    {
        ValidateRemote(remote);
        var args = new List<string> { "fetch" };
        if (prune)
            args.Add("--prune");
        if (!string.IsNullOrEmpty(remote)) args.Add("--");
        if (!string.IsNullOrEmpty(remote))
            args.Add(remote);

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    private static void ValidateRemote(string? remote)
    {
        if (remote is null) return;
        if (!IsRemoteName(remote)) throw new ArgumentException("'remote' must be a configured remote name", nameof(remote));
    }

    internal static bool IsRemoteName(string remote) =>
        Regex.IsMatch(remote, "^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant);

    // ── Merge / Rebase / Conflict Resolution ────────────────────────────

    /// <summary>State files are small; one past the cap is not a state file (never read it).</summary>
    private const int MaxStateFileBytes = 64 * 1024;

    /// <summary>True when the directory exists and is not a reparse point. A symlinked
    /// rebase-merge directory points outside the git dir — never followed.</summary>
    private static bool StateDirExists(string path)
        => Directory.Exists(path) && !new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>
    /// Reads a small git state file, or null when it does not exist, exceeds the cap, or is a
    /// reparse point (a symlinked MERGE_HEAD points OUTSIDE the git dir — never followed).
    /// </summary>
    private static async Task<string?> ReadStateFileAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        if (info.Length > MaxStateFileBytes) return null;
        return (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).Trim();
    }

    /// <summary>
    /// Detects the current merge/rebase/cherry-pick/revert state by checking git state files.
    /// </summary>
    public async Task<GitMergeState> GetMergeState(
        string dir, CancellationToken ct = default)
    {
        var gitDir = await ResolveGitDirAsync(dir, ct).ConfigureAwait(false);
        if (gitDir is null)
        {
            return new GitMergeState
            {
                IsMerging = false, IsRebasing = false,
                IsCherryPicking = false, IsReverting = false,
            };
        }

        var mergeHead = await ReadStateFileAsync(Path.Combine(gitDir, "MERGE_HEAD"), ct).ConfigureAwait(false);
        var isMerging = mergeHead is not null;
        var isRebasing = StateDirExists(Path.Combine(gitDir, "rebase-merge"))
                      || StateDirExists(Path.Combine(gitDir, "rebase-apply"));
        var isCherryPicking = await ReadStateFileAsync(Path.Combine(gitDir, "CHERRY_PICK_HEAD"), ct).ConfigureAwait(false) is not null;
        var isReverting = await ReadStateFileAsync(Path.Combine(gitDir, "REVERT_HEAD"), ct).ConfigureAwait(false) is not null;

        string? rebaseHead = null;
        if (isRebasing)
            rebaseHead = await ReadStateFileAsync(Path.Combine(gitDir, "rebase-merge", "head-name"), ct).ConfigureAwait(false);

        var origHead = await ReadStateFileAsync(Path.Combine(gitDir, "ORIG_HEAD"), ct).ConfigureAwait(false);
        var message = await ReadStateFileAsync(Path.Combine(gitDir, "MERGE_MSG"), ct).ConfigureAwait(false);

        // Get conflicted files from status — use a temporary GitStatusService
        var statusService = new GitStatusService();
        var status = await statusService.GetStatus(dir, ct).ConfigureAwait(false);
        var conflicted = status.Staged
            .Where(f => f.State == GitFileState.Unmerged)
            .ToList();

        return new GitMergeState
        {
            IsMerging = isMerging,
            IsRebasing = isRebasing,
            IsCherryPicking = isCherryPicking,
            IsReverting = isReverting,
            MergeHead = mergeHead,
            RebaseHead = rebaseHead,
            OrigHead = origHead,
            Message = message,
            ConflictedFiles = conflicted,
        };
    }

    /// <summary>
    /// Gets the state of an interactive rebase in progress.
    /// </summary>
    public async Task<GitRebaseState?> GetRebaseState(
        string dir, CancellationToken ct = default)
    {
        var gitDir = await ResolveGitDirAsync(dir, ct).ConfigureAwait(false);
        if (gitDir is null) return null;

        var rebaseMergeDir = Path.Combine(gitDir, "rebase-merge");
        var rebaseApplyDir = Path.Combine(gitDir, "rebase-apply");

        string? activeDir = null;
        bool isInteractive = false;

        if (StateDirExists(rebaseMergeDir))
        {
            activeDir = rebaseMergeDir;
            isInteractive = await ReadStateFileAsync(Path.Combine(rebaseMergeDir, "interactive"), ct).ConfigureAwait(false) is not null;
        }
        else if (StateDirExists(rebaseApplyDir))
        {
            activeDir = rebaseApplyDir;
        }

        if (activeDir == null)
            return null;

        int currentStep = 0;
        int totalSteps = 0;

        var msgNum = await ReadStateFileAsync(Path.Combine(activeDir, "msgnum"), ct).ConfigureAwait(false);
        if (msgNum is not null) int.TryParse(msgNum, out currentStep);

        var end = await ReadStateFileAsync(Path.Combine(activeDir, "end"), ct).ConfigureAwait(false);
        if (end is not null) int.TryParse(end, out totalSteps);

        var currentCommit = await ReadStateFileAsync(Path.Combine(activeDir, "stopped-sha"), ct).ConfigureAwait(false);
        var ontoCommit = await ReadStateFileAsync(Path.Combine(activeDir, "onto"), ct).ConfigureAwait(false);
        var headName = await ReadStateFileAsync(Path.Combine(activeDir, "head-name"), ct).ConfigureAwait(false);

        var doneRaw = await ReadStateFileAsync(Path.Combine(activeDir, "done"), ct).ConfigureAwait(false);
        var done = doneRaw is null ? new List<GitRebaseTodoEntry>() : ParseRebaseTodo(doneRaw);

        var todoRaw = await ReadStateFileAsync(Path.Combine(activeDir, "git-rebase-todo"), ct).ConfigureAwait(false);
        var todo = todoRaw is null ? new List<GitRebaseTodoEntry>() : ParseRebaseTodo(todoRaw);

        var subjects = await ReadSubjectsAsync(dir, [ontoCommit, currentCommit], ct).ConfigureAwait(false);

        return new GitRebaseState
        {
            IsInteractive = isInteractive,
            CurrentStep = currentStep,
            TotalSteps = totalSteps,
            CurrentCommit = currentCommit,
            OntoCommit = ontoCommit,
            HeadName = headName,
            CurrentSubject = currentCommit is null ? null : subjects.GetValueOrDefault(currentCommit),
            OntoSubject = ontoCommit is null ? null : subjects.GetValueOrDefault(ontoCommit),
            OntoName = await FindBranchAtAsync(dir, ontoCommit, headName, ct).ConfigureAwait(false),
            Done = done,
            Todo = todo,
        };
    }

    /// <summary>
    /// A full object id and nothing else. The ids come from files in the git directory, so one is
    /// checked before it becomes a git argument.
    /// </summary>
    private static bool IsObjectId(string? value)
        => value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    private async Task<Dictionary<string, string>> ReadSubjectsAsync(
        string dir, IReadOnlyList<string?> commits, CancellationToken ct)
    {
        var subjects = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var commit in commits)
        {
            // One at a time: git answers a list with nothing at all when a single id is missing.
            if (!IsObjectId(commit) || subjects.ContainsKey(commit!)) continue;
            var result = await RunGitAsync(["log", "-1", "--no-show-signature", "--format=%s", commit!, "--"], dir, ct).ConfigureAwait(false);
            if (result.ExitCode == 0) subjects[commit!] = result.Stdout.Trim();
        }
        return subjects;
    }

    /// <summary>
    /// The branch that points at <paramref name="commit"/>: a local one, else a remote one. Git does
    /// not record which name a rebase was started with, so two candidates answer null, not a guess.
    /// </summary>
    private async Task<string?> FindBranchAtAsync(
        string dir, string? commit, string? rebasedRef, CancellationToken ct)
    {
        if (!IsObjectId(commit)) return null;
        foreach (var root in new[] { "refs/heads/", "refs/remotes/" })
        {
            var result = await RunGitAsync(
                ["for-each-ref", "--points-at", commit!, "--format=%(refname)", root], dir, ct).ConfigureAwait(false);
            if (result.ExitCode != 0) return null;
            var names = result.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(name => name != rebasedRef && !(root == "refs/remotes/" && name.EndsWith("/HEAD", StringComparison.Ordinal)))
                .ToList();
            if (names.Count == 1) return names[0][root.Length..];
            if (names.Count > 1) return null;
        }
        return null;
    }

    /// <summary>
    /// Reads a conflicted file and parses the conflict markers.
    /// </summary>
    public async Task<GitConflictFile?> GetConflictFile(
        string dir, string path, CancellationToken ct = default)
    {
        var fullPath = Path.Combine(dir, path);
        if (!File.Exists(fullPath))
            return null;

        var content = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        if (!content.Contains("<<<<<<<"))
            return null;

        var regions = ParseConflictMarkers(content);
        return new GitConflictFile
        {
            Path = path,
            FullContent = content,
            Regions = regions,
        };
    }

    /// <summary>
    /// Starts a merge.
    /// </summary>
    public async Task<GitCommandResult> Merge(
        string dir, string branch, bool noFf = false, bool squash = false,
        CancellationToken ct = default)
    {
        var args = new List<string> { "merge" };
        if (noFf) args.Add("--no-ff");
        if (squash) args.Add("--squash");
        args.Add("--");
        args.Add(branch);

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Aborts a merge in progress.
    /// </summary>
    public async Task<GitCommandResult> MergeAbort(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["merge", "--abort"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Continues a merge after resolving conflicts (runs commit).
    /// </summary>
    public async Task<GitCommandResult> MergeContinue(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["commit", "--no-edit"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a rebase, unless it would overwrite a file git does not track (<see cref="GitOverwriteGuard"/>).
    /// </summary>
    public async Task<GitCommandResult> Rebase(
        string dir, string onto, bool interactive = false,
        CancellationToken ct = default)
    {
        if (await new GitOverwriteGuard(RunGitAsync).CheckRebaseAsync(dir, onto, ct).ConfigureAwait(false) is { } refused)
            return refused;

        var args = new List<string> { "rebase" };
        if (interactive) args.Add("--interactive");
        args.Add("--");
        args.Add(onto);

        return await RunGitAsync(args, dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Continues a rebase after resolving conflicts.
    /// </summary>
    public async Task<GitCommandResult> RebaseContinue(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["rebase", "--continue"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Aborts a rebase in progress.
    /// </summary>
    public async Task<GitCommandResult> RebaseAbort(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["rebase", "--abort"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Skips the current commit during a rebase.
    /// </summary>
    public async Task<GitCommandResult> RebaseSkip(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["rebase", "--skip"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Edits the rebase todo list (writes the new todo file for interactive rebase).
    /// </summary>
    public async Task<bool> EditRebaseTodo(
        string dir, List<GitRebaseTodoEntry> entries, CancellationToken ct = default)
    {
        var gitDir = await ResolveGitDirAsync(dir, ct).ConfigureAwait(false);
        if (gitDir is null) return false;

        var todoPath = Path.Combine(gitDir, "rebase-merge", "git-rebase-todo");
        // A reparse point here would write OUTSIDE the git dir. Refuse rather than follow.
        if (File.Exists(todoPath) && new FileInfo(todoPath).Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        if (!File.Exists(todoPath))
            return false;

        var sb = new StringBuilder();
        foreach (var entry in entries)
        {
            sb.AppendLine($"{entry.Action} {entry.Hash} {entry.Subject}");
        }

        await File.WriteAllTextAsync(todoPath, sb.ToString(), ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Cherry-picks a commit.
    /// </summary>
    public async Task<GitCommandResult> CherryPick(
        string dir, string hash, CancellationToken ct = default)
    {
        return await RunGitAsync(["cherry-pick", "--", hash], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Aborts a cherry-pick in progress.
    /// </summary>
    public async Task<GitCommandResult> CherryPickAbort(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["cherry-pick", "--abort"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Continues a cherry-pick after resolving conflicts.
    /// </summary>
    public async Task<GitCommandResult> CherryPickContinue(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["cherry-pick", "--continue"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a conflicted file as resolved by staging it.
    /// </summary>
    public async Task<GitCommandResult> MarkResolved(
        string dir, string path, CancellationToken ct = default)
    {
        return await RunGitAsync(["add", "--", path], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks out a specific version of a conflicted file.
    /// </summary>
    public async Task<GitCommandResult> CheckoutConflict(
        string dir, string path, string side, CancellationToken ct = default)
    {
        // side should be "--ours" or "--theirs"
        return await RunGitAsync(["checkout", side, "--", path], dir, ct).ConfigureAwait(false);
    }

    // ── Parse helpers ────────────────────────────────────────────────────

    internal static (int ahead, int behind) ParseTrackInfo(string trackInfo)
    {
        var ahead = 0;
        var behind = 0;

        if (string.IsNullOrWhiteSpace(trackInfo))
            return (ahead, behind);

        var aheadMatch = Regex.Match(trackInfo, @"ahead (\d+)");
        if (aheadMatch.Success)
            int.TryParse(aheadMatch.Groups[1].Value, out ahead);

        var behindMatch = Regex.Match(trackInfo, @"behind (\d+)");
        if (behindMatch.Success)
            int.TryParse(behindMatch.Groups[1].Value, out behind);

        return (ahead, behind);
    }

    internal static List<GitRebaseTodoEntry> ParseRebaseTodo(string content)
    {
        var entries = new List<GitRebaseTodoEntry>();
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line))
                continue;

            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            entries.Add(new GitRebaseTodoEntry
            {
                Action = parts[0],
                Hash = parts[1],
                Subject = parts.Length >= 3 ? parts[2] : "",
            });
        }
        return entries;
    }

    public static List<GitConflictRegion> ParseConflictMarkers(string content)
    {
        var regions = new List<GitConflictRegion>();
        var lines = content.Split('\n');

        int i = 0;
        while (i < lines.Length)
        {
            if (lines[i].StartsWith("<<<<<<<", StringComparison.Ordinal))
            {
                var oursLabel = lines[i].Length > 7 ? lines[i][8..].Trim() : "";
                var startLine = i;
                i++;

                var oursLines = new List<string>();
                List<string>? baseLines = null;
                bool inBase = false;

                while (i < lines.Length && !lines[i].StartsWith("=======", StringComparison.Ordinal))
                {
                    if (lines[i].StartsWith("|||||||", StringComparison.Ordinal))
                    {
                        baseLines = new List<string>();
                        inBase = true;
                        i++;
                        continue;
                    }
                    if (inBase)
                        baseLines!.Add(lines[i]);
                    else
                        oursLines.Add(lines[i]);
                    i++;
                }

                if (i < lines.Length) i++; // skip =======

                var theirsLines = new List<string>();
                while (i < lines.Length && !lines[i].StartsWith(">>>>>>>", StringComparison.Ordinal))
                {
                    theirsLines.Add(lines[i]);
                    i++;
                }

                var theirsLabel = (i < lines.Length && lines[i].Length > 7)
                    ? lines[i][8..].Trim() : "";
                var endLine = i;

                regions.Add(new GitConflictRegion
                {
                    StartLine = startLine,
                    EndLine = endLine,
                    OursContent = string.Join("\n", oursLines),
                    TheirsContent = string.Join("\n", theirsLines),
                    BaseContent = baseLines != null ? string.Join("\n", baseLines) : null,
                    OursLabel = oursLabel,
                    TheirsLabel = theirsLabel,
                });
            }
            i++;
        }

        return regions;
    }
}
