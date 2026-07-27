using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Shared infrastructure for git sub-services: process runner and common constants.
/// </summary>
public abstract class GitServiceBase
{
    protected const string EndMarker = "---END---";
    protected const string FieldSep = "\x1f"; // Unit separator for custom formats

    private readonly ProcessRunnerDelegate? _processRunner;

    protected GitServiceBase() { }

    protected GitServiceBase(ProcessRunnerDelegate processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    /// <summary>Executes git with one process argument per token.</summary>
    public async Task<GitCommandResult> RunGitAsync(
        IReadOnlyList<string> args, string workDir, CancellationToken ct = default)
    {
        try
        {
            string stdout;
            string stderr;
            int exitCode;
            if (_processRunner is not null)
            {
                (stdout, stderr, exitCode) = await _processRunner("git", args, workDir, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                (stdout, stderr, exitCode) = await ProcessRunner.RunAsync(
                    "git", args, ct, workingDirectory: workDir, outputEncoding: Encoding.UTF8)
                    .ConfigureAwait(false);
            }
            return new GitCommandResult { ExitCode = exitCode, Stdout = stdout, Stderr = stderr };
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new GitCommandResult { ExitCode = -1, Stdout = string.Empty,
                Stderr = "git is not installed or not on PATH" };
        }
    }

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
    /// Returns the root directory of the git repository, or null if not in one.
    /// </summary>
    public async Task<string?> GetRepositoryRoot(string dir, CancellationToken ct = default)
    {
        var result = await RunGitAsync(["rev-parse", "--show-toplevel"], dir, ct)
            .ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Stdout.Trim() : null;
    }
}
