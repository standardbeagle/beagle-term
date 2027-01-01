using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>The git of this machine, for tests that run it.</summary>
internal static class InstalledGit
{
    private static readonly Lazy<Version> Installed = new(() =>
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), ["--version"])
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(TestTimeouts.Hang);
        return GitHistoryPreviewService.ParseVersion(output)
            ?? throw new InvalidOperationException($"git --version said: {output}");
    });

    /// <summary>A file that is never made: to git, a config without settings.</summary>
    private static readonly string NoConfig = TestTemp.NewPath("no-config-");

    /// <summary>Told the arguments of every git that a test starts from here on in this flow of calls.</summary>
    public static readonly AsyncLocal<Action<IReadOnlyList<string>>?> Started = new();

    public static Version Version => Installed.Value;

    /// <summary>Runs git in <paramref name="folder"/>, away from this machine's settings.</summary>
    /// <param name="input">What git reads; null leaves it the one of the test host.</param>
    /// <param name="objects">The private objects of a result, or null for only the repository's own.</param>
    public static (int Code, string Output) Run(string folder, string[] args, string? objects = null, string? input = null)
    {
        Started.Value?.Invoke(args);
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), args)
        {
            WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            RedirectStandardInput = input is not null, StandardInputEncoding = input is null ? null : new System.Text.UTF8Encoding(false),
            // Git writes UTF-8; without this a Windows console's own code page decodes it.
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["GIT_CONFIG_GLOBAL"] = NoConfig;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_EDITOR"] = "true";
        if (objects is not null) start.Environment["GIT_OBJECT_DIRECTORY"] = objects;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(TestTimeouts.Hang);
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }

    /// <summary>Skips a <c>SkippableFact</c> on a machine whose git cannot preview a rebase.</summary>
    public static void SkipUnlessItPreviews() => Skip.If(Version < GitHistoryPreviewService.MinimumGit,
        $"needs git {GitHistoryPreviewService.MinimumGit} or newer, this machine has {Version}");
}
