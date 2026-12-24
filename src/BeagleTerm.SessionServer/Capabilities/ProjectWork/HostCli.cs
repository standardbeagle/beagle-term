using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>What a program answered. <paramref name="Complete"/> false: it was stopped for time or size, and the output is a part.</summary>
internal sealed record CliAnswer(string Stdout, string Stderr, int ExitCode, bool Complete = true);

/// <summary>Runs one of the user's own programs on this host for a read, with the login the user gave it.</summary>
internal static class HostCli
{
    internal const long MaxOutputBytes = 4 * 1024 * 1024;

    /// <summary>The program's full path, null when it is not on this host.</summary>
    internal static string? Find(string program)
    {
        var found = AgentExecutableResolver.Resolve(program);
        return Path.IsPathFullyQualified(found) && File.Exists(found) ? found : null;
    }

    /// <summary>Null when there is no such program or it could not be started. It reads no input, so it cannot stop at a question nobody sees.</summary>
    internal static async Task<CliAnswer?> RunAsync(string? program, IReadOnlyList<string> args, Dictionary<string, string> environment,
        TimeSpan budget, CancellationToken ct)
    {
        if (program is null) return null;
        try
        {
            var r = await ProcessRunner.RunCappedAsync(program, args, ct, new ProcessRunner.Options
            {
                // Not a repository: a program may read its settings or its remotes.
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Timeout = budget, MaxOutputBytes = MaxOutputBytes, OutputEncoding = System.Text.Encoding.UTF8,
                Environment = environment, NullStandardInput = true,
            }).ConfigureAwait(false);
            return new CliAnswer(r.Stdout, r.Stderr, r.ExitCode, !r.Truncated && !r.TimedOut);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ServerLog.Log($"project work: {Path.GetFileNameWithoutExtension(program)} could not be started ({ex.GetType().Name})");
            return null;
        }
    }
}
