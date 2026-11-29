namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Git bisect operations.
/// </summary>
public sealed class GitBisectService : GitServiceBase
{
    public GitBisectService() { }

    public GitBisectService(ProcessRunnerDelegate processRunner) : base(processRunner) { }

    /// <summary>
    /// Starts a bisect session between a known bad and good commit.
    /// </summary>
    public async Task<GitCommandResult> StartBisect(
        string dir, string bad, string good, CancellationToken ct = default)
    {
        RequireNonOption(bad, nameof(bad));
        RequireNonOption(good, nameof(good));
        return await RunGitAsync(["bisect", "start", bad, good], dir, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the current bisect revision as good.
    /// </summary>
    public async Task<GitCommandResult> BisectGood(
        string dir, string? rev = null, CancellationToken ct = default)
    {
        return await RunGitAsync(MarkArgs("good", rev), dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the current bisect revision as bad.
    /// </summary>
    public async Task<GitCommandResult> BisectBad(
        string dir, string? rev = null, CancellationToken ct = default)
    {
        return await RunGitAsync(MarkArgs("bad", rev), dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Skips the current bisect revision (untestable).
    /// </summary>
    public async Task<GitCommandResult> BisectSkip(
        string dir, string? rev = null, CancellationToken ct = default)
    {
        return await RunGitAsync(MarkArgs("skip", rev), dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>git bisect good|bad|skip [&lt;rev&gt;]</c>. The revision is guarded as a non-option instead
    /// of behind <c>--</c>: bisect's terms take revisions only, git does not accept <c>--</c> there,
    /// and it rejected the mark as a bad revision named "--" — every mark of a named revision
    /// failed.
    /// </summary>
    private static IReadOnlyList<string> MarkArgs(string term, string? rev)
    {
        if (string.IsNullOrEmpty(rev)) return ["bisect", term];
        RequireNonOption(rev, nameof(rev));
        return ["bisect", term, rev];
    }

    /// <summary>
    /// Ends the bisect session and returns to the original HEAD.
    /// </summary>
    public async Task<GitCommandResult> BisectReset(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["bisect", "reset"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the bisect log as a list of entries.
    /// </summary>
    public async Task<List<GitBisectLogEntry>> GetBisectLog(
        string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["bisect", "log"], dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
            return [];

        return ParseBisectLogOutput(result.Stdout);
    }

    /// <summary>
    /// Returns the current state of an active bisect session.
    /// Checks .git/BISECT_START and parses bisect log output to determine progress.
    /// </summary>
    public async Task<GitBisectState> GetBisectState(
        string dir, CancellationToken ct = default)
    {
        // Check if bisect is active by looking for .git/BISECT_START
        var repoRoot = await GetRepositoryRoot(dir, ct).ConfigureAwait(false);
        if (repoRoot is null)
            return new GitBisectState { IsActive = false, Status = "not a git repository" };

        var bisectStartPath = Path.Combine(repoRoot, ".git", "BISECT_START");
        if (!File.Exists(bisectStartPath))
            return new GitBisectState { IsActive = false, Status = "no bisect in progress" };

        // Get the bisect log to extract good/bad refs and progress
        var logResult = await RunGitAsync(["bisect", "log"], dir, ct).ConfigureAwait(false);
        if (logResult.ExitCode != 0)
            return new GitBisectState { IsActive = true, Status = "bisect active (log unavailable)" };

        var good = new List<string>();
        string? bad = null;
        string? firstBad = null;

        foreach (var line in logResult.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#'))
                continue;

            // Lines like: git bisect good <hash>
            //             git bisect bad <hash>
            if (line.StartsWith("git bisect good ", StringComparison.Ordinal))
                good.Add(line["git bisect good ".Length..].Trim());
            else if (line.StartsWith("git bisect bad ", StringComparison.Ordinal))
                bad = line["git bisect bad ".Length..].Trim();
        }

        // The terms given to `git bisect start <bad> <good>` are logged as the start line, not as
        // good/bad lines, so the log alone reports no bad and no good until the first step. The
        // refs are what git itself bisects on: read them, and keep the log's answer only when they
        // cannot be read.
        var badRef = await RunGitAsync(["rev-parse", "--verify", "--quiet", "refs/bisect/bad"], dir, ct)
            .ConfigureAwait(false);
        if (badRef.ExitCode == 0 && !string.IsNullOrWhiteSpace(badRef.Stdout))
            bad = badRef.Stdout.Trim();
        var goodRefs = await RunGitAsync(["for-each-ref", "--format=%(objectname)", "refs/bisect/good-*"], dir, ct)
            .ConfigureAwait(false);
        if (goodRefs.ExitCode == 0)
        {
            var fromRefs = goodRefs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fromRefs.Length > 0)
                good = [.. fromRefs];
        }

        // Get current HEAD to report which commit is being tested
        var headResult = await RunGitAsync(["rev-parse", "--short", "HEAD"], dir, ct)
            .ConfigureAwait(false);
        var current = headResult.ExitCode == 0 ? headResult.Stdout.Trim() : null;

        int? stepsRemaining = null;
        var status = "bisecting";

        // Check if bisect has concluded by looking for remaining commits
        var viewResult = await RunGitAsync(["bisect", "view", "--oneline"], dir, ct)
            .ConfigureAwait(false);
        if (viewResult.ExitCode == 0)
        {
            var viewLines = viewResult.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            stepsRemaining = viewLines.Length;

            // The bisect has concluded when the only candidate left is the bad commit itself —
            // that commit is the first bad one. BISECT_EXPECTED_REV is NOT that signal: git writes
            // it on every checkout it makes for testing, so it exists from `bisect start` onwards
            // and reading it reported "found" (with the commit under test as the culprit) on the
            // very first step, which hid the Good/Bad buttons in the bisect panel.
            var onlyCandidate = viewLines.Length == 1
                ? viewLines[0].Split(' ', 2)[0].Trim()
                : null;
            if (!string.IsNullOrEmpty(onlyCandidate) && bad is not null
                && bad.StartsWith(onlyCandidate, StringComparison.OrdinalIgnoreCase))
            {
                firstBad = bad;
                status = "found";
                stepsRemaining = 0;
            }
        }
        else if (viewResult.Stderr.Contains("no more commits to test"))
        {
            status = "done";
            stepsRemaining = 0;
        }

        return new GitBisectState
        {
            IsActive = true,
            Current = current,
            Good = good,
            Bad = bad,
            StepsRemaining = stepsRemaining,
            Status = status,
            FirstBad = firstBad,
        };
    }

    internal static List<GitBisectLogEntry> ParseBisectLogOutput(string output)
    {
        var entries = new List<GitBisectLogEntry>();

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                // Comment lines from bisect log: "# status: ..."
                entries.Add(new GitBisectLogEntry
                {
                    Action = "comment",
                    Message = line[2..],
                });
                continue;
            }

            // Command lines: "git bisect start", "git bisect good <hash>", etc.
            if (!line.StartsWith("git bisect ", StringComparison.Ordinal))
                continue;

            var rest = line["git bisect ".Length..];
            var spaceIndex = rest.IndexOf(' ');

            string action;
            string? hash = null;

            if (spaceIndex >= 0)
            {
                action = rest[..spaceIndex];
                hash = rest[(spaceIndex + 1)..].Trim();
            }
            else
            {
                action = rest.Trim();
            }

            entries.Add(new GitBisectLogEntry
            {
                Hash = string.IsNullOrEmpty(hash) ? null : hash,
                Action = action,
                Message = line,
            });
        }

        return entries;
    }
}
