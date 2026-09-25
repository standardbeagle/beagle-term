using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Git status, staging, and diff operations.
/// </summary>
public sealed class GitStatusService : GitServiceBase
{
    private static readonly Regex HunkHeaderRegex = new(
        @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@",
        RegexOptions.Compiled);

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
            if (line.StartsWith("# branch.head "))
            {
                branch = line["# branch.head ".Length..];
            }
            else if (line.StartsWith("# branch.upstream "))
            {
                trackingBranch = line["# branch.upstream ".Length..];
            }
            else if (line.StartsWith("# branch.ab "))
            {
                var ab = line["# branch.ab ".Length..].Split(' ');
                if (ab.Length >= 2)
                {
                    int.TryParse(ab[0], out ahead);    // +N
                    int.TryParse(ab[1], out behind);    // -N
                    ahead = Math.Abs(ahead);
                    behind = Math.Abs(behind);
                }
            }
            else if (line.StartsWith("1 ") || line.StartsWith("2 "))
            {
                ParsePorcelainV2Entry(line, staged, unstaged);
            }
            else if (line.StartsWith("u "))
            {
                hasConflicts = true;
                ParsePorcelainV2Unmerged(line, staged);
            }
            else if (line.StartsWith("? "))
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

    internal static GitDiffResult ParseDiffOutput(string output, bool truncated = false)
    {
        var files = new List<GitFileDiff>();
        var totalInsertions = 0;
        var totalDeletions = 0;

        // Split on diff headers
        var fileSections = Regex.Split(output, @"(?=^diff --git )", RegexOptions.Multiline);

        foreach (var section in fileSections)
        {
            if (!section.StartsWith("diff --git "))
                continue;

            var fileDiff = ParseFileDiff(section);
            files.Add(fileDiff);
            totalInsertions += fileDiff.Insertions;
            totalDeletions += fileDiff.Deletions;
        }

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
    }

    private static GitFileDiff ParseFileDiff(string section)
    {
        var lines = section.Split('\n');
        string? path = null;
        string? oldPath = null;
        var isBinary = false;
        var hunks = new List<GitHunk>();
        var insertions = 0;
        var deletions = 0;

        var i = 0;

        // Parse header lines
        while (i < lines.Length)
        {
            var line = lines[i];

            if (line.StartsWith("diff --git "))
            {
                // diff --git a/path b/path
                var match = Regex.Match(line, @"diff --git a/(.+) b/(.+)");
                if (match.Success)
                {
                    oldPath = match.Groups[1].Value;
                    path = match.Groups[2].Value;
                }
                i++;
            }
            else if (line.StartsWith("rename from "))
            {
                oldPath = line["rename from ".Length..];
                i++;
            }
            else if (line.StartsWith("rename to "))
            {
                path = line["rename to ".Length..];
                i++;
            }
            else if (line.StartsWith("Binary files"))
            {
                isBinary = true;
                i++;
            }
            else if (line.StartsWith("@@"))
            {
                break;
            }
            else
            {
                i++;
            }
        }

        // If not a rename, clear oldPath (it's the same as path)
        if (oldPath == path)
            oldPath = null;

        // Parse hunks
        while (i < lines.Length)
        {
            if (!lines[i].StartsWith("@@"))
            {
                i++;
                continue;
            }

            var hunkMatch = HunkHeaderRegex.Match(lines[i]);
            if (!hunkMatch.Success)
            {
                i++;
                continue;
            }

            var oldStart = int.Parse(hunkMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var oldCount = hunkMatch.Groups[2].Success
                ? int.Parse(hunkMatch.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
            var newStart = int.Parse(hunkMatch.Groups[3].Value, CultureInfo.InvariantCulture);
            var newCount = hunkMatch.Groups[4].Success
                ? int.Parse(hunkMatch.Groups[4].Value, CultureInfo.InvariantCulture) : 1;

            var hunk = new GitHunk
            {
                Header = lines[i],
                OldStart = oldStart,
                OldCount = oldCount,
                NewStart = newStart,
                NewCount = newCount,
            };

            i++;
            var oldLine = oldStart;
            var newLine = newStart;

            while (i < lines.Length && !lines[i].StartsWith("@@") && !lines[i].StartsWith("diff --git "))
            {
                var hunkLine = lines[i];
                if (hunkLine.Length == 0)
                {
                    // Empty context line
                    hunk.Lines.Add(new GitDiffLine
                    {
                        Type = GitDiffLineType.Context,
                        Content = string.Empty,
                        OldLineNumber = oldLine,
                        NewLineNumber = newLine,
                    });
                    oldLine++;
                    newLine++;
                }
                else if (hunkLine[0] == '+')
                {
                    hunk.Lines.Add(new GitDiffLine
                    {
                        Type = GitDiffLineType.Addition,
                        Content = hunkLine[1..],
                        NewLineNumber = newLine,
                    });
                    newLine++;
                    insertions++;
                }
                else if (hunkLine[0] == '-')
                {
                    hunk.Lines.Add(new GitDiffLine
                    {
                        Type = GitDiffLineType.Deletion,
                        Content = hunkLine[1..],
                        OldLineNumber = oldLine,
                    });
                    oldLine++;
                    deletions++;
                }
                else if (hunkLine[0] == ' ')
                {
                    hunk.Lines.Add(new GitDiffLine
                    {
                        Type = GitDiffLineType.Context,
                        Content = hunkLine[1..],
                        OldLineNumber = oldLine,
                        NewLineNumber = newLine,
                    });
                    oldLine++;
                    newLine++;
                }
                else if (hunkLine.StartsWith("\\ No newline at end of file"))
                {
                    // Skip this marker
                }

                i++;
            }

            hunks.Add(hunk);
        }

        return new GitFileDiff
        {
            Path = path ?? string.Empty,
            OldPath = oldPath,
            Hunks = hunks,
            Insertions = insertions,
            Deletions = deletions,
            IsBinary = isBinary,
        };
    }
}
