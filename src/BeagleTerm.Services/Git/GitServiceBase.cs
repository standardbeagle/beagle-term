using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Shared infrastructure for git sub-services: process runner and common constants.
/// </summary>
public abstract partial class GitServiceBase
{
    protected const string EndMarker = "---END---";
    protected const string FieldSep = "\x1f"; // Unit separator for custom formats

    /// <summary>
    /// Approximate cap on captured git output. A generated diff, a blame of a huge file, or a
    /// tag/branch listing is unbounded; without this the whole thing lands in one string and is
    /// serialized again. Mirrors <c>file.*</c>'s byte cap (security requirement 2).
    /// </summary>
    internal const long MaxCapturedOutputBytes = 8L * 1024 * 1024;

    /// <summary>Network operations traverse a remote that may be unreachable; local reads do not.</summary>
    internal static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(120);
    /// <summary>
    /// A fetch, pull or push that is asked for its progress (<see cref="Progress"/>) ends once it has written nothing for
    /// <see cref="TransferQuiet"/>, or after <see cref="TransferTimeout"/>: ended while it gets on, the next try begins from nothing.
    /// </summary>
    internal static readonly TimeSpan TransferQuiet = TimeSpan.FromMinutes(5), TransferTimeout = TimeSpan.FromHours(2);
    /// <summary>Without a terminal git says nothing while it gets on, unless it is asked to.</summary>
    protected const string Progress = "--progress";
    /// <summary>Killed, nobody knows whether the remote took it, and a <c>pre-push</c> hook can run a test suite.</summary>
    internal static readonly TimeSpan LeasedPushTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Git must never wait on a human. An editor invoked by <c>rebase --continue</c> /
    /// <c>cherry-pick --continue</c> blocks the request forever; a credential prompt does the
    /// same. <c>GIT_ASKPASS=true</c> answers empty and fails auth fast rather than hanging.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> GitEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_EDITOR"] = "true",
            ["GIT_SEQUENCE_EDITOR"] = "true",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_ASKPASS"] = "true",
        };

    private static readonly HashSet<string> NetworkCommands = new(StringComparer.Ordinal)
    {
        "fetch", "pull", "push", "clone", "ls-remote", "submodule",
    };

    /// <summary>
    /// Commands that write commits one after another. They take as long as the branch is long, and a
    /// deadline KILLS git: the user is left halfway through, with git's lock file still in place.
    /// </summary>
    private static readonly HashSet<string> ReplayCommands = new(StringComparer.Ordinal)
    {
        "rebase", "cherry-pick", "merge", "revert",
    };

    /// <summary>
    /// How long git may run, or null for no limit. <c>pull --rebase</c> has none either: the fetch
    /// before it (<see cref="GitBranchService.Pull"/>) is what an unreachable remote runs out on.
    /// </summary>
    internal static TimeSpan? TimeoutFor(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return LocalTimeout;
        // Killed, it leaves every ref it had locked locked, and with a slow hook of the user's it is not git that hangs.
        if (args[0] == "update-ref") return null;
        // Killed, it leaves a folder with files of two versions.
        if (args[0] == "checkout" && args.Contains("-B")) return null;
        // All files of a repository, for GitHistoryTestFolder: as long as there are files. Who asked for it can stop it.
        if (args[0] == "checkout" && args.Contains("--detach") && args.Contains("--force")) return null;
        if (ReplayCommands.Contains(args[0]) || (args[0] == "pull" && args.Contains("--rebase"))) return null;
        if (args[0] == "push" && !args.Contains("--dry-run") && args.Any(a => a.StartsWith("--force-with-lease=", StringComparison.Ordinal))) return LeasedPushTimeout;
        if (QuietFor(args) is not null) return TransferTimeout;
        return NetworkCommands.Contains(args[0]) ? NetworkTimeout : LocalTimeout;
    }

    /// <summary>How long git may write nothing, or null when only <see cref="TimeoutFor"/> counts.</summary>
    internal static TimeSpan? QuietFor(IReadOnlyList<string> args)
        => args is ["fetch" or "pull" or "push", Progress, ..] ? TransferQuiet : null;

    /// <summary>What <see cref="TransferQuiet"/> is measured with.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>Told each time git has written something.</summary>
    internal Action? Heard { get; init; }

    /// <summary>"Receiving objects:  45% (9/20), 1.2 MiB | 3 MiB/s" and "remote: Enumerating objects: 20, done.", in any language, and what git adds to them.</summary>
    [GeneratedRegex(@"^(remote: )?([^:]+: +\d+(% \(\d+/\d+\))?(, .*)?|Total \d+ \(delta .*|Delta compression using .*)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressLine();

    /// <summary>
    /// What git wrote to stderr without its progress, as if it had not been asked for. Git writes that once a second or for each
    /// percent, so that <see cref="TransferTimeout"/> of it stays far below <see cref="MaxCapturedOutputBytes"/>.
    /// </summary>
    internal static string WithoutProgress(string stderr)
        // Git goes back to the start of the line for each new state: only the last one is a line.
        => string.Join('\n', stderr.Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l[(l.LastIndexOf('\r') + 1)..]).Where(l => !ProgressLine().IsMatch(l)));

    /// <summary>Test seam: told the arguments of every git that is started from here on in this flow of calls.</summary>
    internal static readonly AsyncLocal<Action<IReadOnlyList<string>>?> Started = new();

    private readonly ProcessRunnerDelegate? _processRunner;

    protected GitServiceBase() { }

    protected GitServiceBase(ProcessRunnerDelegate processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    /// <summary>Executes git with one process argument per token.</summary>
    public Task<GitCommandResult> RunGitAsync(
        IReadOnlyList<string> args, string workDir, CancellationToken ct = default)
        => RunGitCoreAsync(args, workDir, standardInput: null, environment: null, ct);

    /// <summary>Executes git with <paramref name="environment"/> on top of <see cref="GitEnvironment"/>.</summary>
    protected Task<GitCommandResult> RunGitAsync(
        IReadOnlyList<string> args, string workDir, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
        => RunGitCoreAsync(args, workDir, standardInput: null, environment, ct);

    /// <summary>
    /// Executes git with <paramref name="standardInput"/> written to its stdin (<c>git apply</c>).
    /// Same environment, timeout and output cap as every other git call. An injected runner has
    /// no stdin, so this always runs the real git.
    /// </summary>
    protected Task<GitCommandResult> RunGitAsync(
        IReadOnlyList<string> args, string workDir, string standardInput, CancellationToken ct)
        => RunGitCoreAsync(args, workDir, standardInput, environment: null, ct);

    /// <summary>Both: <paramref name="standardInput"/> to stdin, and <paramref name="environment"/> on top of the usual one.</summary>
    protected Task<GitCommandResult> RunGitAsync(
        IReadOnlyList<string> args, string workDir, string standardInput, IReadOnlyDictionary<string, string> environment, CancellationToken ct)
        => RunGitCoreAsync(args, workDir, standardInput, environment, ct);

    /// <summary><paramref name="environment"/> on top of <see cref="GitEnvironment"/>.</summary>
    protected static IReadOnlyDictionary<string, string> WithGitEnvironment(IReadOnlyDictionary<string, string> environment) =>
        GitEnvironment.Where(e => !environment.ContainsKey(e.Key)).Concat(environment).ToDictionary(StringComparer.Ordinal);

    private async Task<GitCommandResult> RunGitCoreAsync(
        IReadOnlyList<string> args, string workDir, string? standardInput,
        IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        var (timeout, quiet) = (TimeoutFor(args), QuietFor(args));
        try
        {
            if (_processRunner is not null && standardInput is null)
            {
                var (stdout, stderr, exitCode) = await _processRunner("git", args, workDir, ct)
                    .ConfigureAwait(false);
                var (capped, truncated) = CapOutput(stdout);
                return new GitCommandResult
                {
                    ExitCode = exitCode,
                    Stdout = capped,
                    Stderr = quiet is null ? stderr : WithoutProgress(stderr),
                    StdoutTruncated = truncated,
                };
            }

            // What a download that fails leaves is a file as large as what came, and the next try begins from nothing.
            var packs = args is ["fetch" or "pull", ..] && await CommonGitDirAsync(workDir, ct).ConfigureAwait(false) is { } gitDir ? GitTempPacks.Before(gitDir) : null;
            ProcessRunner.BoundedResult outcome = default;
            var began = Stopwatch.GetTimestamp();
            try
            {
                Started.Value?.Invoke(args);
                outcome = await ProcessRunner.RunCappedAsync("git", args, ct, new ProcessRunner.Options
                {
                    WorkingDirectory = workDir,
                    Timeout = timeout,
                    QuietTimeout = quiet,
                    Clock = Clock,
                    Heard = Heard,
                    AskToStop = true,
                    OutputEncoding = Encoding.UTF8,
                    MaxOutputBytes = MaxCapturedOutputBytes,
                    Environment = environment is null ? GitEnvironment : WithGitEnvironment(environment),
                    NullStandardInput = true,
                    StandardInput = standardInput,
                }).ConfigureAwait(false);
            }
            finally
            {
                // Cancelled, there is no outcome: it was ended all the same.
                if (packs is not null && outcome is not { Stdout: not null, ExitCode: 0, TimedOut: false }) await packs.RemoveNewAsync().ConfigureAwait(false);
            }

            if (quiet is { } silence && outcome.TimedOut)
            {
                var why = Stopwatch.GetElapsedTime(began) >= timeout
                    ? $"Git was not done after {timeout.Value.TotalHours:F0} hours and was ended."
                    : $"Git got no further for {silence.TotalMinutes:F0} minutes and was ended.";
                return new GitCommandResult { ExitCode = -1, Stdout = outcome.Stdout, Stderr = why, PublicError = why };
            }

            return new GitCommandResult
            {
                ExitCode = outcome.TimedOut ? -1 : outcome.ExitCode,
                Stdout = outcome.Stdout,
                Stderr = outcome.TimedOut
                    ? $"git command timed out after {timeout?.TotalSeconds:F0}s"
                    : quiet is null ? outcome.Stderr : WithoutProgress(outcome.Stderr),
                StdoutTruncated = outcome.Truncated,
            };
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new GitCommandResult { ExitCode = -1, Stdout = string.Empty,
                Stderr = "git is not installed or not on PATH" };
        }
    }

    private static (string Text, bool Truncated) CapOutput(string text)
        => text.Length <= MaxCapturedOutputBytes
            ? (text, false)
            : (text[..(int)MaxCapturedOutputBytes], true);

    protected static void RequireNonOption(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value[0] == '-')
            throw new ArgumentException($"'{parameterName}' must not be option-shaped", parameterName);
    }

    /// <summary>
    /// Returns true if the directory is inside a git repository.
    /// </summary>
    public async Task<bool> IsGitRepository(string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["rev-parse", "--is-inside-work-tree"], dir, ct)
            .ConfigureAwait(false);
        return result.ExitCode == 0 && result.Stdout.Trim() == "true";
    }

    /// <summary>
    /// The repository's real git directory. In a linked worktree or a submodule, .git is a FILE
    /// (a gitdir: pointer), never a directory — probing .git directly finds nothing, so
    /// merge/rebase state in a worktree read as "not merging" and the conflict UI never appeared,
    /// and a bisect there read as none in progress.
    /// </summary>
    protected async Task<string?> ResolveGitDirAsync(string dir, CancellationToken ct)
    {
        var result = await RunGitAsync(["rev-parse", "--absolute-git-dir"], dir, ct).ConfigureAwait(false);
        if (result.ExitCode != 0) return null;
        var path = result.Stdout.Trim();
        return path.Length > 0 ? path : null;
    }

    /// <summary>The git directory that all worktrees of the repository share, which is where its objects are.</summary>
    private async Task<string?> CommonGitDirAsync(string dir, CancellationToken ct)
    {
        var result = await RunGitAsync(["rev-parse", "--path-format=absolute", "--git-common-dir"], dir, ct).ConfigureAwait(false);
        return result.ExitCode == 0 && result.Stdout.Trim() is { Length: > 0 } path ? path : null;
    }

    /// <summary>
    /// Returns the root directory of the git repository, or null if not in one.
    /// </summary>
    public async Task<string?> GetRepositoryRoot(string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["rev-parse", "--show-toplevel"], dir, ct)
            .ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Stdout.Trim() : null;
    }
}
