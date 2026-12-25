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

    public static Version Version => Installed.Value;

    /// <summary>Skips a <c>SkippableFact</c> on a machine whose git cannot preview a rebase.</summary>
    public static void SkipUnlessItPreviews() => Skip.If(Version < GitHistoryPreviewService.MinimumGit,
        $"needs git {GitHistoryPreviewService.MinimumGit} or newer, this machine has {Version}");
}
