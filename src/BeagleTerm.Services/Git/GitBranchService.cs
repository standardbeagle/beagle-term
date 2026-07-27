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
        if (!Regex.IsMatch(remote, "^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant))
            throw new ArgumentException("'remote' must be a configured remote name", nameof(remote));
    }

    // ── Merge / Rebase / Conflict Resolution ────────────────────────────

    /// <summary>
    /// Detects the current merge/rebase/cherry-pick/revert state by checking .git directory files.
    /// </summary>
    public async Task<GitMergeState> GetMergeState(
        string dir, CancellationToken ct = default)
    {
        var gitDir = Path.Combine(dir, ".git");
        if (!Directory.Exists(gitDir))
        {
            return new GitMergeState
            {
                IsMerging = false, IsRebasing = false,
                IsCherryPicking = false, IsReverting = false,
            };
        }

        var isMerging = File.Exists(Path.Combine(gitDir, "MERGE_HEAD"));
        var isRebasing = Directory.Exists(Path.Combine(gitDir, "rebase-merge"))
                      || Directory.Exists(Path.Combine(gitDir, "rebase-apply"));
        var isCherryPicking = File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD"));
        var isReverting = File.Exists(Path.Combine(gitDir, "REVERT_HEAD"));

        string? mergeHead = null;
        if (isMerging)
        {
            var path = Path.Combine(gitDir, "MERGE_HEAD");
            mergeHead = (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).Trim();
        }

        string? rebaseHead = null;
        if (isRebasing)
        {
            var path = Path.Combine(gitDir, "rebase-merge", "head-name");
            if (File.Exists(path))
                rebaseHead = (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).Trim();
        }

        string? origHead = null;
        var origPath = Path.Combine(gitDir, "ORIG_HEAD");
        if (File.Exists(origPath))
            origHead = (await File.ReadAllTextAsync(origPath, ct).ConfigureAwait(false)).Trim();

        string? message = null;
        var msgPath = Path.Combine(gitDir, "MERGE_MSG");
        if (File.Exists(msgPath))
            message = (await File.ReadAllTextAsync(msgPath, ct).ConfigureAwait(false)).Trim();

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
        var rebaseMergeDir = Path.Combine(dir, ".git", "rebase-merge");
        var rebaseApplyDir = Path.Combine(dir, ".git", "rebase-apply");

        string? activeDir = null;
        bool isInteractive = false;

        if (Directory.Exists(rebaseMergeDir))
        {
            activeDir = rebaseMergeDir;
            isInteractive = File.Exists(Path.Combine(rebaseMergeDir, "interactive"));
        }
        else if (Directory.Exists(rebaseApplyDir))
        {
            activeDir = rebaseApplyDir;
        }

        if (activeDir == null)
            return null;

        int currentStep = 0;
        int totalSteps = 0;
        string? currentCommit = null;
        string? ontoCommit = null;
        string? headName = null;

        var msgNumPath = Path.Combine(activeDir, "msgnum");
        if (File.Exists(msgNumPath))
            int.TryParse((await File.ReadAllTextAsync(msgNumPath, ct).ConfigureAwait(false)).Trim(), out currentStep);

        var endPath = Path.Combine(activeDir, "end");
        if (File.Exists(endPath))
            int.TryParse((await File.ReadAllTextAsync(endPath, ct).ConfigureAwait(false)).Trim(), out totalSteps);

        var stoppedPath = Path.Combine(activeDir, "stopped-sha");
        if (File.Exists(stoppedPath))
            currentCommit = (await File.ReadAllTextAsync(stoppedPath, ct).ConfigureAwait(false)).Trim();

        var ontoPath = Path.Combine(activeDir, "onto");
        if (File.Exists(ontoPath))
            ontoCommit = (await File.ReadAllTextAsync(ontoPath, ct).ConfigureAwait(false)).Trim();

        var headNamePath = Path.Combine(activeDir, "head-name");
        if (File.Exists(headNamePath))
            headName = (await File.ReadAllTextAsync(headNamePath, ct).ConfigureAwait(false)).Trim();

        var done = new List<GitRebaseTodoEntry>();
        var donePath = Path.Combine(activeDir, "done");
        if (File.Exists(donePath))
            done = ParseRebaseTodo(await File.ReadAllTextAsync(donePath, ct).ConfigureAwait(false));

        var todo = new List<GitRebaseTodoEntry>();
        var todoPath = Path.Combine(activeDir, "git-rebase-todo");
        if (File.Exists(todoPath))
            todo = ParseRebaseTodo(await File.ReadAllTextAsync(todoPath, ct).ConfigureAwait(false));

        return new GitRebaseState
        {
            IsInteractive = isInteractive,
            CurrentStep = currentStep,
            TotalSteps = totalSteps,
            CurrentCommit = currentCommit,
            OntoCommit = ontoCommit,
            HeadName = headName,
            Done = done,
            Todo = todo,
        };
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
    /// Starts a rebase.
    /// </summary>
    public async Task<GitCommandResult> Rebase(
        string dir, string onto, bool interactive = false,
        CancellationToken ct = default)
    {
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
        var todoPath = Path.Combine(dir, ".git", "rebase-merge", "git-rebase-todo");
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
            if (lines[i].StartsWith("<<<<<<<"))
            {
                var oursLabel = lines[i].Length > 7 ? lines[i][8..].Trim() : "";
                var startLine = i;
                i++;

                var oursLines = new List<string>();
                List<string>? baseLines = null;
                bool inBase = false;

                while (i < lines.Length && !lines[i].StartsWith("======="))
                {
                    if (lines[i].StartsWith("|||||||"))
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
                while (i < lines.Length && !lines[i].StartsWith(">>>>>>>"))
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
