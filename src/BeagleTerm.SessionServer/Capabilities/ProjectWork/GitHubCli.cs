using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>What <c>gh</c> answered. <paramref name="Complete"/> false: it was stopped for time or size, and the output is a part.</summary>
internal sealed record GitHubCliAnswer(string Stdout, string Stderr, int ExitCode, bool Complete = true);

/// <summary>GitHub's own command line on this host; tests fake it.</summary>
internal interface IGitHubCli
{
    /// <summary>Null when <c>gh</c> is not on this host or could not be started.</summary>
    Task<GitHubCliAnswer?> RunAsync(IReadOnlyList<string> args, CancellationToken ct);
}

/// <summary>
/// Runs <c>gh</c> with the login the user gave it. BeagleTerm never sees the token: it asks <c>gh</c> to make the request,
/// and never for the token itself.
/// </summary>
internal sealed class GitHubCli(Func<string?>? find = null) : IGitHubCli
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    internal const long MaxOutputBytes = 4 * 1024 * 1024;

    /// <summary>It must neither ask a question nobody sees nor mix its own notes into the answer.</summary>
    private static readonly Dictionary<string, string> Quiet = new()
    {
        ["GH_PROMPT_DISABLED"] = "1", ["GH_NO_UPDATE_NOTIFIER"] = "1", ["GH_DEBUG"] = "", ["NO_COLOR"] = "1", ["CLICOLOR_FORCE"] = "0",
        ["GH_FORCE_TTY"] = "", ["GH_PAGER"] = "",
    };

    private readonly Func<string?> _find = find ?? Find;

    private static string? Find()
    {
        var found = AgentExecutableResolver.Resolve("gh");
        return Path.IsPathFullyQualified(found) && File.Exists(found) ? found : null;
    }

    public async Task<GitHubCliAnswer?> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (_find() is not { } gh) return null;
        try
        {
            var r = await ProcessRunner.RunCappedAsync(gh, args, ct, new ProcessRunner.Options
            {
                // Not a repository: gh would read its remotes.
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Timeout = Budget, MaxOutputBytes = MaxOutputBytes, OutputEncoding = System.Text.Encoding.UTF8,
                Environment = Quiet, NullStandardInput = true,
            }).ConfigureAwait(false);
            return new GitHubCliAnswer(r.Stdout, r.Stderr, r.ExitCode, !r.Truncated && !r.TimedOut);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ServerLog.Log($"project work: gh could not be started ({ex.GetType().Name})");
            return null;
        }
    }
}
