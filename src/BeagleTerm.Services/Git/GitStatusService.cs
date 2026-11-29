using System.Globalization;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Git status, staging, and diff operations.
/// </summary>
public sealed partial class GitStatusService : GitServiceBase
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeaderRegex();

    public GitStatusService() { }

    public GitStatusService(ProcessRunnerDelegate processRunner) : base(processRunner) { }

    /// <summary>
    /// Parses <c>git status --porcelain=v2 --branch -z</c> into a typed result.
    /// </summary>
    /// <remarks>
    /// <c>-z</c>, because without it git C-quotes any path with a quote, a backslash, a control
    /// character or (under the default <c>core.quotePath</c>) a non-ASCII byte: <c>é.txt</c>
    /// arrived as <c>"\303\251.txt"</c>, quotes included, and staging that "path" back failed.
    /// With it every record is NUL-terminated and verbatim, and a rename carries its original
    /// path as the NEXT record rather than after a tab.
    /// </remarks>
    public async Task<GitStatusResult> GetStatus(
        string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["status", "--porcelain=v2", "--branch", "-z"], dir, ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new GitStatusResult { Branch = "HEAD" };
        }

        var branch = "HEAD";
        string? trackingBranch = null;
        var ahead = 0;
        var behind = 0;
        var staged = new List<GitFileStatus>();
        var unstaged = new List<GitFileStatus>();
        var untracked = new List<GitFileStatus>();
        var hasConflicts = false;

        var records = SplitZ(result.Stdout).ToList();
        for (var i = 0; i < records.Count; i++)
        {
            var line = records[i];
            if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                branch = line["# branch.head ".Length..];
            }
            else if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                trackingBranch = line["# branch.upstream ".Length..];
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var ab = line["# branch.ab ".Length..].Split(' ');
                if (ab.Length >= 2)
                {
                    int.TryParse(ab[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out ahead);    // +N
                    int.TryParse(ab[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out behind);    // -N
                    ahead = Math.Abs(ahead);
                    behind = Math.Abs(behind);
                }
            }
            else if (line.StartsWith("1 ", StringComparison.Ordinal))
            {
                ParsePorcelainV2Entry(line, origPath: null, staged, unstaged);
            }
            else if (line.StartsWith("2 ", StringComparison.Ordinal))
            {
                if (i + 1 >= records.Count) break; // a capped listing ended inside the record
                ParsePorcelainV2Entry(line, origPath: records[++i], staged, unstaged);
            }
            else if (line.StartsWith("u ", StringComparison.Ordinal))
            {
                hasConflicts = true;
                ParsePorcelainV2Unmerged(line, staged);
            }
            else if (line.StartsWith("? ", StringComparison.Ordinal))
            {
                var path = line[2..];
                untracked.Add(new GitFileStatus
                {
                    Path = path,
                    State = GitFileState.Untracked,
                });
            }
        }

        return new GitStatusResult
        {
            Branch = branch,
            TrackingBranch = trackingBranch,
            Ahead = ahead,
            Behind = behind,
            Staged = staged,
            Unstaged = unstaged,
            Untracked = untracked,
            HasConflicts = hasConflicts,
        };
    }

    /// <summary>
    /// Stages specific files. <paramref name="paths"/> are resolved by git relative to
    /// <paramref name="dir"/>; the paths <see cref="GetStatus"/> reports are relative to the
    /// worktree ROOT, so a caller feeding status paths back in must pass the root as
    /// <paramref name="dir"/> (the Git RPC authority canonicalizes to it; the PowerShell
    /// objects carry it as <c>RepoPath</c>).
    /// </summary>
    public async Task<GitCommandResult> StageFiles(
        string dir, IEnumerable<string> paths, CancellationToken ct = default)
    {
        return await RunGitAsync(["add", "--", .. paths], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Unstages specific files.
    /// </summary>
    public async Task<GitCommandResult> UnstageFiles(
        string dir, IEnumerable<string> paths, CancellationToken ct = default)
    {
        return await RunGitAsync(["restore", "--staged", "--", .. paths], dir, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Stages all changes.
    /// </summary>
    public async Task<GitCommandResult> StageAll(
        string dir, CancellationToken ct = default)
    {
        return await RunGitAsync(["add", "-A"], dir, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stages a specific hunk using git apply --cached.
    /// </summary>
    public Task<GitCommandResult> StageHunk(
        string dir, string patchContent, CancellationToken ct = default)
        => RunGitAsync(["apply", "--cached"], dir, patchContent, ct);

    /// <summary>
    /// Returns a diff for the working directory or staging area.
    /// </summary>
    public async Task<GitDiffResult> GetDiff(
        string dir, bool staged = false, string? path = null, CancellationToken ct = default)
    {
        var args = new List<string> { "diff" };
        if (staged)
            args.Add("--cached");
        if (!string.IsNullOrEmpty(path))
        {
            args.Add("--");
            args.Add(path);
        }

        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new GitDiffResult
            {
                Stats = new GitDiffStats { FilesChanged = 0, Insertions = 0, Deletions = 0 },
            };
        }

        return ParseDiffOutput(result.Stdout, result.StdoutTruncated);
    }

    /// <summary>
    /// At most this many paths go into one inventory reply, files first and then untracked, in
    /// git's order. The totals still describe the whole listing.
    /// </summary>
    public const int MaxListedPaths = 2000;

    /// <summary>
    /// The patch of ONE path since the branch left <paramref name="baseRef"/>: the working tree
    /// against the merge-base, so committed and uncommitted work both show. Passing the rename
    /// source as <paramref name="oldPath"/> lets git pair the two into one rename patch.
    /// </summary>
    /// <remarks>
    /// The answer is typed: <c>no-merge-base</c> only when git says the two share no history,
    /// <c>git-failed</c> with an allowlisted reason for anything else that went wrong, and
    /// <see cref="GitPatchSinceBase.Partial"/> when this one patch hit the output cap. A path that
    /// no longer differs is <c>ok</c> with no files. Paths are root-relative and taken literally
    /// (<c>:(literal)</c>), so no pathspec magic in a name can widen the request.
    /// </remarks>
    public async Task<GitPatchSinceBase> GetDiffSinceBase(
        string dir, string baseRef, string? path = null, string? oldPath = null, CancellationToken ct = default)
    {
        RequireNonOption(baseRef, nameof(baseRef));
        var (sha, failure) = await MergeBaseAsync(dir, baseRef, ct).ConfigureAwait(false);
        if (sha is null) return new GitPatchSinceBase { Result = failure!.Value.Result, Reason = failure.Value.Reason };

        var args = new List<string> { "diff", "--no-color", "--no-ext-diff", "-M", sha, "--" };
        if (!string.IsNullOrEmpty(oldPath)) args.Add(LiteralPathspec(oldPath));
        if (!string.IsNullOrEmpty(path)) args.Add(LiteralPathspec(path));
        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return new GitPatchSinceBase { Result = GitSinceBaseResult.GitFailed, Reason = FailureReason(result, GitSinceBaseFailure.DiffFailed), MergeBase = sha };
        return new GitPatchSinceBase
        {
            Result = GitSinceBaseResult.Ok,
            MergeBase = sha,
            Diff = ParseDiffOutput(result.Stdout, result.StdoutTruncated),
            Partial = result.StdoutTruncated,
        };
    }

    /// <summary>
    /// A branch's change inventory since it left <paramref name="baseRef"/>: which paths differ
    /// from the merge-base (committed or not), their status letters and line counts, and the
    /// untracked files beside them. Names and counts cost a few bytes per file, so this is complete
    /// where one capped patch stream was not — a file whose patch would sort past the cap is still
    /// listed, and its own patch is one <see cref="GetDiffSinceBase"/> away.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three listings, run once each and parsed whole: <c>diff --name-status -z</c> IS the list
    /// (which paths, and their status), <c>diff --numstat -z</c> is joined to it by path (the new
    /// path of a rename), and <c>ls-files --others --exclude-standard -z</c> gives the untracked
    /// files. They are three invocations, not a snapshot, so the join is one-sided on purpose: a
    /// listed path with no numstat line has no counts, and a numstat line for a path not in the
    /// list is dropped. <see cref="GitChangeTotals.Insertions"/> / <c>Deletions</c> sum only joined
    /// lines, so the totals always describe the rows that exist.
    /// </para>
    /// <para>
    /// At most <see cref="MaxListedPaths"/> paths are carried; the totals count the whole listing.
    /// A listing that hit the output cap makes <see cref="GitChangesSinceBase.Complete"/> false and
    /// loses only its unterminated last record. <paramref name="pathPrefix"/> narrows all three to
    /// one subtree as a literal pathspec; the caller contains it first.
    /// </para>
    /// </remarks>
    public async Task<GitChangesSinceBase> GetChangesSinceBase(
        string dir, string baseRef, string? pathPrefix = null, CancellationToken ct = default)
    {
        RequireNonOption(baseRef, nameof(baseRef));
        var (sha, failure) = await MergeBaseAsync(dir, baseRef, ct).ConfigureAwait(false);
        if (sha is null) return new GitChangesSinceBase { Result = failure!.Value.Result, Reason = failure.Value.Reason };

        var pathspec = new List<string> { "--" };
        if (!string.IsNullOrEmpty(pathPrefix)) pathspec.Add(LiteralPathspec(pathPrefix));

        var nameStatus = await RunGitAsync(
            ["diff", "--no-color", "--no-ext-diff", "-M", "--name-status", "-z", sha, .. pathspec], dir, ct).ConfigureAwait(false);
        if (nameStatus.ExitCode != 0) return ChangesFailed(nameStatus, sha);
        var numstat = await RunGitAsync(
            ["diff", "--no-color", "--no-ext-diff", "-M", "--numstat", "-z", sha, .. pathspec], dir, ct).ConfigureAwait(false);
        if (numstat.ExitCode != 0) return ChangesFailed(numstat, sha);
        var others = await RunGitAsync(
            ["ls-files", "--others", "--exclude-standard", "-z", .. pathspec], dir, ct).ConfigureAwait(false);
        if (others.ExitCode != 0) return ChangesFailed(others, sha);

        var counts = ParseNumstatZ(numstat.Stdout);
        var all = new List<GitChangedFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int insertions = 0, deletions = 0;
        foreach (var (status, path, oldPath) in ParseNameStatusZ(nameStatus.Stdout))
        {
            if (!seen.Add(path)) continue; // an unmerged path can be reported twice
            var file = new GitChangedFile { Path = path, OldPath = oldPath, Status = status };
            if (counts.TryGetValue(path, out var c))
            {
                file = file with { Insertions = c.Binary ? null : c.Insertions, Deletions = c.Binary ? null : c.Deletions, Binary = c.Binary };
                if (!c.Binary) { insertions += c.Insertions; deletions += c.Deletions; }
            }
            all.Add(file);
        }
        var untracked = SplitZ(others.Stdout).ToList();

        var files = all.Take(MaxListedPaths).ToList();
        var listedUntracked = untracked.Take(MaxListedPaths - files.Count).ToList();
        return new GitChangesSinceBase
        {
            Result = GitSinceBaseResult.Ok,
            MergeBase = sha,
            Files = files,
            Untracked = listedUntracked,
            Totals = new GitChangeTotals { Files = all.Count, Insertions = insertions, Deletions = deletions, Untracked = untracked.Count },
            Listed = files.Count + listedUntracked.Count,
            Complete = !nameStatus.StdoutTruncated && !numstat.StdoutTruncated && !others.StdoutTruncated,
        };
    }

    /// <summary>
    /// The merge-base, or why there is none. <c>git merge-base</c> exits 1 with nothing printed for
    /// "no common ancestor" and 128 for an error, so only the first is <c>no-merge-base</c>.
    /// </summary>
    private async Task<(string? Sha, (string Result, string? Reason)? Failure)> MergeBaseAsync(
        string dir, string baseRef, CancellationToken ct)
    {
        var mb = await RunGitAsync(["merge-base", baseRef, "HEAD"], dir, ct).ConfigureAwait(false);
        var sha = mb.Stdout.Trim();
        if (mb.ExitCode == 0 && sha.Length > 0) return (sha, null);
        if (mb.ExitCode == 1 && sha.Length == 0) return (null, (GitSinceBaseResult.NoMergeBase, null));
        var reason = mb.ExitCode == 128 && mb.Stderr.Contains("Not a valid object name", StringComparison.Ordinal)
            ? GitSinceBaseFailure.BadRevision
            : FailureReason(mb, GitSinceBaseFailure.MergeBaseFailed);
        return (null, (GitSinceBaseResult.GitFailed, reason));
    }

    private static GitChangesSinceBase ChangesFailed(GitCommandResult r, string sha) => new()
    {
        Result = GitSinceBaseResult.GitFailed,
        Reason = FailureReason(r, GitSinceBaseFailure.ListFailed),
        MergeBase = sha,
    };

    /// <summary>An allowlisted reason for a failed invocation; the runner's own markers for a timeout and a missing git, else <paramref name="fallback"/>.</summary>
    private static string FailureReason(GitCommandResult r, string fallback)
    {
        if (r.ExitCode == -1 && r.Stderr.StartsWith("git command timed out", StringComparison.Ordinal)) return GitSinceBaseFailure.TimedOut;
        if (r.ExitCode == -1 && r.Stderr.StartsWith("git is not installed", StringComparison.Ordinal)) return GitSinceBaseFailure.GitUnavailable;
        return fallback;
    }

    /// <summary>
    /// A root-relative path as a pathspec git takes literally — no <c>:(top)</c>, <c>:!</c> or glob
    /// can ride in on a file name. Containment is the caller's; this refuses only what no contained
    /// path can be.
    /// </summary>
    internal static string LiteralPathspec(string path)
    {
        // A backslash is a separator only on Windows; on Linux it is a legal file-name character.
        var p = OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
        if (p.Length == 0 || p[0] == '/' || p.Contains('\0') || System.IO.Path.IsPathRooted(path)
            || p.Split('/').Any(segment => segment == ".."))
            throw new ArgumentException("A since-base path must be relative to the worktree root", nameof(path));
        return ":(literal)" + p;
    }

    /// <summary>NUL-terminated records; an unterminated last record (a capped listing) is dropped.</summary>
    internal static IEnumerable<string> SplitZ(string output)
    {
        var tokens = output.Split('\0');
        // The last token is "" when the output ended on a terminator; otherwise it is the record
        // the cap cut in half. Either way it is not a record.
        for (var i = 0; i < tokens.Length - 1; i++)
            if (tokens[i].Length > 0) yield return tokens[i];
    }

    /// <summary><c>--name-status -z</c>: <c>X\0path\0</c>, or <c>R100\0old\0new\0</c> for a rename or copy.</summary>
    internal static IEnumerable<(string Status, string Path, string? OldPath)> ParseNameStatusZ(string output)
    {
        var tokens = SplitZ(output).ToList();
        for (var i = 0; i < tokens.Count;)
        {
            var status = tokens[i];
            var letter = status[..1];
            if (letter is "R" or "C")
            {
                if (i + 2 >= tokens.Count) yield break; // a capped listing ended inside the record
                yield return (letter, tokens[i + 2], tokens[i + 1]);
                i += 3;
            }
            else
            {
                if (i + 1 >= tokens.Count) yield break;
                yield return (letter, tokens[i + 1], null);
                i += 2;
            }
        }
    }

    /// <summary>
    /// <c>--numstat -z</c> by path:  <c>ins\tdel\tpath\0</c>, or <c>ins\tdel\t\0old\0new\0</c> for a
    /// rename (keyed by the new path). <c>-</c> counts are a binary file.
    /// </summary>
    internal static Dictionary<string, (int Insertions, int Deletions, bool Binary)> ParseNumstatZ(string output)
    {
        var byPath = new Dictionary<string, (int, int, bool)>(StringComparer.Ordinal);
        foreach (var e in ParseNumstatEntriesZ(output))
            byPath[e.Path] = (e.Insertions, e.Deletions, e.Binary);
        return byPath;
    }

    /// <summary>
    /// <c>--numstat -z</c> records in git's order, each with the path it had before a rename. The
    /// one reader of that format: the commit detail parsed plain <c>--numstat</c> on its own, so a
    /// rename's path was git's display form (<c>src/{a =&gt; b}.cs</c>) and a quoted name kept its
    /// quotes and octal escapes.
    /// </summary>
    internal static List<(string Path, string? OldPath, int Insertions, int Deletions, bool Binary)> ParseNumstatEntriesZ(string output)
    {
        var entries = new List<(string, string?, int, int, bool)>();
        var tokens = output.Split('\0');
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            // A leading newline is the (empty) --format= header's line end, not part of the record.
            var parts = tokens[i].TrimStart('\n').Split('\t', 3);
            if (parts.Length < 3) continue;
            string path;
            string? oldPath = null;
            if (parts[2].Length == 0)
            {
                if (i + 2 >= tokens.Length - 1) break; // capped inside a rename record
                oldPath = tokens[i + 1];
                path = tokens[i + 2];
                i += 2;
            }
            else
            {
                path = parts[2];
            }
            var binary = parts[0] == "-" || parts[1] == "-";
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ins);
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var del);
            entries.Add((path, oldPath, ins, del, binary));
        }
        return entries;
    }

    /// <summary>
    /// Returns a diff between two refs.
    /// </summary>
    public async Task<GitDiffResult> GetDiffBetween(
        string dir, string from, string to, CancellationToken ct = default)
    {
        RequireNonOption(from, nameof(from));
        RequireNonOption(to, nameof(to));
        var result = await RunGitAsync(["diff", $"{from}..{to}", "--"], dir, ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return new GitDiffResult
            {
                Stats = new GitDiffStats { FilesChanged = 0, Insertions = 0, Deletions = 0 },
            };
        }

        return ParseDiffOutput(result.Stdout, result.StdoutTruncated);
    }

    /// <summary>
    /// Creates a commit with the given message.
    /// </summary>
    public async Task<GitCommandResult> Commit(
        string dir, string message, bool amend = false, CancellationToken ct = default)
    {
        var args = new List<string> { "commit" };
        if (amend) args.Add("--amend");
        args.Add("-m");
        args.Add(message);
        return await RunGitAsync(args, dir, ct)
            .ConfigureAwait(false);
    }

    // -- Private parsing methods --

    /// <summary>
    /// One <c>-z</c> entry. Ordinary: <c>1 XY sub mH mI mW hH hI path</c>. Rename or copy:
    /// <c>2 XY sub mH mI mW hH hI Xscore path</c>, whose original path is the following record.
    /// The rename form has ten fields, not nine: split as nine, its "path" was <c>R100 new</c>.
    /// </summary>
    internal static void ParsePorcelainV2Entry(
        string record, string? origPath, List<GitFileStatus> staged, List<GitFileStatus> unstaged)
    {
        var isRenameOrCopy = record[0] == '2';
        var fields = isRenameOrCopy ? 10 : 9;
        var parts = record.Split(' ', fields);
        if (parts.Length < fields)
            return;

        var xy = parts[1];
        char stagedCode = xy[0];
        char unstagedCode = xy[1];
        var path = parts[fields - 1];
        var oldPath = isRenameOrCopy ? origPath : null;

        if (stagedCode != '.')
        {
            staged.Add(new GitFileStatus
            {
                Path = path,
                State = MapStatusCode(stagedCode),
                OldPath = oldPath,
            });
        }

        if (unstagedCode != '.')
        {
            unstaged.Add(new GitFileStatus
            {
                Path = path,
                State = MapStatusCode(unstagedCode),
                OldPath = oldPath,
            });
        }
    }

    internal static void ParsePorcelainV2Unmerged(
        string line, List<GitFileStatus> staged)
    {
        // Unmerged entry: u XY sub m1 m2 m3 mW h1 h2 h3 path
        var parts = line.Split(' ', 11);
        if (parts.Length < 11)
            return;

        staged.Add(new GitFileStatus
        {
            Path = parts[10],
            State = GitFileState.Unmerged,
        });
    }

    internal static GitFileState MapStatusCode(char code) => code switch
    {
        'A' => GitFileState.Added,
        'M' => GitFileState.Modified,
        'D' => GitFileState.Deleted,
        'R' => GitFileState.Renamed,
        'C' => GitFileState.Copied,
        'U' => GitFileState.Unmerged,
        '?' => GitFileState.Untracked,
        _ => GitFileState.Modified,
    };

    /// <summary>
    /// Parses unified <c>git diff</c> output. One forward scan over the lines, ordinal
    /// comparisons only.
    ///
    /// <para>
    /// It used to <c>Regex.Split</c> the output into per-file sections with a multiline
    /// lookahead, <c>Split('\n')</c> each section again, and test every line with
    /// culture-sensitive <c>StartsWith</c> — at the 8 MB capture cap that was seconds of CPU per
    /// request (GitOutputBoundsTests' 8 MB diff: see the commit for numbers). The result is
    /// field-for-field what that parser produced (<c>GitDiffParserTests</c> checks it
    /// differentially against the old implementation) with one deliberate exception: the old
    /// parser read each file section's terminating newline as an empty context line closing its
    /// last hunk. That line is gone.
    /// </para>
    /// </summary>
    internal static GitDiffResult ParseDiffOutput(string output, bool truncated = false)
    {
        var files = new List<GitFileDiff>();
        var totalInsertions = 0;
        var totalDeletions = 0;
        DiffFileBuilder? file = null;

        var span = output.AsSpan();
        var pos = 0;
        while (true)
        {
            var nl = span[pos..].IndexOf('\n');
            var line = nl < 0 ? span[pos..] : span.Slice(pos, nl);

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                if (file is not null) Finish(file);
                file = new DiffFileBuilder(line);
            }
            else if (nl >= 0 || !line.IsEmpty)
            {
                // The empty remainder after the output's final newline is not a line. Read as
                // one (as was the newline before each next header), it became an empty context
                // line closing every file's last hunk: a numbered blank line the file does not
                // have (git apply ignores it past the header's counts; the diff view did not).
                file?.Accept(line);
            }

            if (nl < 0) break;
            pos += nl + 1;
        }

        if (file is not null) Finish(file);

        return new GitDiffResult
        {
            Files = files,
            Truncated = truncated,
            Stats = new GitDiffStats
            {
                FilesChanged = files.Count,
                Insertions = totalInsertions,
                Deletions = totalDeletions,
            },
        };

        void Finish(DiffFileBuilder builder)
        {
            var fileDiff = builder.Build();
            files.Add(fileDiff);
            totalInsertions += fileDiff.Insertions;
            totalDeletions += fileDiff.Deletions;
        }
    }

    [GeneratedRegex(@"diff --git a/(.+) b/(.+)")]
    private static partial Regex DiffHeaderPathsRegex();

    /// <summary>One file's section of a diff, fed a line at a time.</summary>
    private sealed class DiffFileBuilder
    {
        private string? _path;
        private string? _oldPath;
        private bool _isBinary;
        private bool _inHeader = true;
        private readonly List<GitHunk> _hunks = [];
        private GitHunk? _hunk;
        private int _oldLine;
        private int _newLine;
        private int _insertions;
        private int _deletions;

        public DiffFileBuilder(ReadOnlySpan<char> headerLine)
        {
            // Fast path for the shape git prints, "diff --git a/<old> b/<new>": the regex's greedy
            // (.+) takes the LAST " b/" that still leaves a non-empty tail. Anything else (no
            // a/ prefix, quoted paths, no such " b/") goes to the regex itself, so the answer is
            // the regex's in every case.
            const string prefix = "diff --git a/";
            if (headerLine.StartsWith(prefix, StringComparison.Ordinal))
            {
                var rest = headerLine[prefix.Length..];
                var k = rest.LastIndexOf(" b/", StringComparison.Ordinal);
                while (k >= 1 && k + 3 >= rest.Length)
                    k = rest[..k].LastIndexOf(" b/", StringComparison.Ordinal);
                if (k >= 1)
                {
                    _oldPath = rest[..k].ToString();
                    _path = rest[(k + 3)..].ToString();
                    return;
                }
            }

            var match = DiffHeaderPathsRegex().Match(headerLine.ToString());
            if (match.Success)
            {
                _oldPath = match.Groups[1].Value;
                _path = match.Groups[2].Value;
            }
        }

        public void Accept(ReadOnlySpan<char> line)
        {
            if (_inHeader)
            {
                if (line.StartsWith("rename from ", StringComparison.Ordinal))
                    _oldPath = line["rename from ".Length..].ToString();
                else if (line.StartsWith("rename to ", StringComparison.Ordinal))
                    _path = line["rename to ".Length..].ToString();
                else if (line.StartsWith("Binary files", StringComparison.Ordinal))
                    _isBinary = true;
                else if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    // Header over: the old parser cleared a non-rename's oldPath here.
                    _inHeader = false;
                    if (_oldPath == _path) _oldPath = null;
                    StartHunk(line);
                }
                return;
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                StartHunk(line);
                return;
            }

            // Lines after a header that is not a valid hunk header belong to no hunk.
            if (_hunk is null) return;

            if (line.IsEmpty)
            {
                _hunk.Lines.Add(new GitDiffLine
                {
                    Type = GitDiffLineType.Context,
                    Content = string.Empty,
                    OldLineNumber = _oldLine++,
                    NewLineNumber = _newLine++,
                });
            }
            else if (line[0] == '+')
            {
                _hunk.Lines.Add(new GitDiffLine
                {
                    Type = GitDiffLineType.Addition,
                    Content = line[1..].ToString(),
                    NewLineNumber = _newLine++,
                });
                _insertions++;
            }
            else if (line[0] == '-')
            {
                _hunk.Lines.Add(new GitDiffLine
                {
                    Type = GitDiffLineType.Deletion,
                    Content = line[1..].ToString(),
                    OldLineNumber = _oldLine++,
                });
                _deletions++;
            }
            else if (line[0] == ' ')
            {
                _hunk.Lines.Add(new GitDiffLine
                {
                    Type = GitDiffLineType.Context,
                    Content = line[1..].ToString(),
                    OldLineNumber = _oldLine++,
                    NewLineNumber = _newLine++,
                });
            }
            // Anything else ("\ No newline at end of file", noise) is not a diff line.
        }

        private void StartHunk(ReadOnlySpan<char> line)
        {
            var header = line.ToString();
            int oldStart, oldCount, newStart, newCount;
            if (!TryParseHunkHeader(line, out oldStart, out oldCount, out newStart, out newCount))
            {
                var match = HunkHeaderRegex().Match(header);
                if (!match.Success)
                {
                    _hunk = null;
                    return;
                }

                oldStart = int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                oldCount = match.Groups[2].Success
                    ? int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) : 1;
                newStart = int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
                newCount = match.Groups[4].Success
                    ? int.Parse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture) : 1;
            }

            _hunk = new GitHunk
            {
                Header = header,
                OldStart = oldStart,
                OldCount = oldCount,
                NewStart = newStart,
                NewCount = newCount,
            };
            _hunks.Add(_hunk);
            _oldLine = oldStart;
            _newLine = newStart;
        }

        /// <summary>
        /// <see cref="HunkHeaderRegex"/> without the regex, for the ASCII shape git prints. Returns
        /// false for anything outside that shape (the caller then asks the regex, which also
        /// matches non-ASCII \d digits), so it accepts only what the regex accepts, with the
        /// same captures.
        /// </summary>
        private static bool TryParseHunkHeader(ReadOnlySpan<char> line,
            out int oldStart, out int oldCount, out int newStart, out int newCount)
        {
            oldStart = oldCount = newStart = newCount = 0;
            if (!line.StartsWith("@@ -", StringComparison.Ordinal)) return false;
            var rest = line[4..];

            if (!TakeRange(ref rest, out oldStart, out oldCount)) return false;
            if (!rest.StartsWith(" +", StringComparison.Ordinal)) return false;
            rest = rest[2..];
            if (!TakeRange(ref rest, out newStart, out newCount)) return false;
            return rest.StartsWith(" @@", StringComparison.Ordinal);

            static bool TakeRange(ref ReadOnlySpan<char> s, out int start, out int count)
            {
                start = 0;
                count = 1;
                var n = Digits(s);
                if (n == 0) return false;
                start = int.Parse(s[..n], NumberStyles.None, CultureInfo.InvariantCulture);
                s = s[n..];
                if (!s.IsEmpty && s[0] == ',')
                {
                    var m = Digits(s[1..]);
                    if (m == 0) return false;
                    count = int.Parse(s.Slice(1, m), NumberStyles.None, CultureInfo.InvariantCulture);
                    s = s[(1 + m)..];
                }
                return true;
            }

            static int Digits(ReadOnlySpan<char> s)
            {
                var i = 0;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                return i;
            }
        }

        public GitFileDiff Build()
        {
            if (_inHeader && _oldPath == _path) _oldPath = null;
            return new GitFileDiff
            {
                Path = _path ?? string.Empty,
                OldPath = _oldPath,
                Hunks = _hunks,
                Insertions = _insertions,
                Deletions = _deletions,
                IsBinary = _isBinary,
            };
        }
    }
}
