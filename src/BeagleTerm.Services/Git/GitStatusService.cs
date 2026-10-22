using System.Diagnostics;
using System.Globalization;
using System.Text;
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
    /// Parses git status --porcelain=v2 --branch into a typed result.
    /// </summary>
    public async Task<GitStatusResult> GetStatus(
        string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["status", "--porcelain=v2", "--branch"], dir, ct)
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

        foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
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
            else if (line.StartsWith("1 ", StringComparison.Ordinal) || line.StartsWith("2 ", StringComparison.Ordinal))
            {
                ParsePorcelainV2Entry(line, staged, unstaged);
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
    public async Task<GitCommandResult> StageHunk(
        string dir, string patchContent, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("apply");
        psi.ArgumentList.Add("--cached");

        using var process = new System.Diagnostics.Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception)
        {
            return new GitCommandResult
            {
                ExitCode = -1,
                Stdout = string.Empty,
                Stderr = "git is not installed or not on PATH",
            };
        }

        string stdout;
        string stderr;
        try
        {
            await process.StandardInput.WriteAsync(patchContent.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            stdout = await stdoutTask.ConfigureAwait(false);
            stderr = await stderrTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* best effort; preserve cancellation */ }
            throw;
        }

        return new GitCommandResult
        {
            ExitCode = process.ExitCode,
            Stdout = stdout,
            Stderr = stderr,
        };
    }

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
    /// What a branch has changed since it left <paramref name="baseRef"/>: the working tree against the
    /// merge-base, so committed and uncommitted work both show. Null when the two share no history.
    /// </summary>
    public async Task<(string MergeBase, GitDiffResult Diff)?> GetDiffSinceBase(
        string dir, string baseRef, string? path = null, CancellationToken ct = default)
    {
        RequireNonOption(baseRef, nameof(baseRef));
        var mb = await RunGitAsync(["merge-base", baseRef, "HEAD"], dir, ct).ConfigureAwait(false);
        var sha = mb.Stdout.Trim();
        if (mb.ExitCode != 0 || sha.Length == 0) return null;

        var args = new List<string> { "diff", sha, "--" };
        if (!string.IsNullOrEmpty(path)) args.Add(path);
        var result = await RunGitAsync(args, dir, ct).ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        return (sha, ParseDiffOutput(result.Stdout, result.StdoutTruncated));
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

    internal static void ParsePorcelainV2Entry(
        string line, List<GitFileStatus> staged, List<GitFileStatus> unstaged)
    {
        // Porcelain v2 ordinary entry: 1 XY sub mH mI mW hH hI path
        // Porcelain v2 rename/copy:    2 XY sub mH mI mW hH hI Xscore path\torigPath
        var parts = line.Split(' ', 9);
        if (parts.Length < 9)
            return;

        var xy = parts[1];
        var isRenameOrCopy = parts[0] == "2";

        char stagedCode = xy[0];
        char unstagedCode = xy[1];

        string path;
        string? oldPath = null;

        if (isRenameOrCopy)
        {
            var pathPart = parts[8];
            var tabIndex = pathPart.IndexOf('\t');
            if (tabIndex >= 0)
            {
                path = pathPart[..tabIndex];
                oldPath = pathPart[(tabIndex + 1)..];
            }
            else
            {
                path = pathPart;
            }
        }
        else
        {
            path = parts[8];
        }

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
