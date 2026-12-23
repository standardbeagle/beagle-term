using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Utilities;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// The session server stands in a session's folder while a line runs there (<c>ProcessFolder</c>), and that folder may
/// be deleted meanwhile. A program started without a folder inherits it: some abort there, and on Windows it holds the
/// user's folder open. So everything the session server starts names its folder.
/// </summary>
public sealed class ChildFolderInvariantTests
{
    // A start that hands its folder on, or leaves naming it to the code that launches it.
    private static readonly string[] Exempt =
    [
        "SessionEnvironmentLauncher.cs", // stands in for the user's command, which runs where the user's line does
        "WorktrackSource.cs",            // McpStdioClient.Launch names it
    ];

    // Source text in strings, or a command line that is built and never started.
    private static readonly string[] ExemptTests =
        ["ChildFolderInvariantTests.cs", "HandlerErrorLeakInvariantTests.cs", "FleetToolGateTests.cs", "DetachedProcessLauncherTests.cs"];

    private static readonly Regex Start = new(@"new\s+(System\.Diagnostics\.)?ProcessStartInfo\b|ProcessStartInfo\s+\w+\s*=\s*new\(|Process\.Start\(""");

    internal static IEnumerable<int> StartsWithoutAFolder(string source)
    {
        var lines = SourceStrippers.CSharp(source).Code.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!Start.IsMatch(lines[i])) continue;
            // Its own lines: up to the next start, so a neighbour's folder does not count.
            var own = lines.Skip(i + 1).Take(45).TakeWhile(l => !Start.IsMatch(l)).Prepend(lines[i]);
            if (!own.Any(l => l.Contains("WorkingDirectory"))) yield return i + 1;
        }
    }

    [Fact]
    public void EveryProgramTheSessionServerStarts_NamesItsFolder()
    {
        var bad = StartsWithoutAFolder(["src/BeagleTerm.Core", "src/BeagleTerm.Services", "src/BeagleTerm.SessionServer"], Exempt);

        Assert.True(bad.Count == 0, "Set WorkingDirectory (LaunchDirectory.ForChildren() when no folder was asked for):\n" + string.Join('\n', bad));
    }

    /// <summary>A session under test moves the test process too, and its folder is deleted when that test ends.</summary>
    [Fact]
    public void EveryProgramATestStarts_NamesItsFolder()
    {
        var bad = StartsWithoutAFolder(["tests/BeagleTerm.Tests"], ExemptTests);

        Assert.True(bad.Count == 0, "Set WorkingDirectory (AppContext.BaseDirectory when the folder does not matter):\n" + string.Join('\n', bad));
    }

    private static List<string> StartsWithoutAFolder(string[] folders, string[] exempt) => folders
        .SelectMany(p => Directory.EnumerateFiles(Path.Combine(RepoRoot(), p), "*.cs", SearchOption.AllDirectories))
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !exempt.Contains(Path.GetFileName(f)))
        .SelectMany(f => StartsWithoutAFolder(File.ReadAllText(f)).Select(n => $"{Path.GetRelativePath(RepoRoot(), f)}:{n}"))
        .ToList();

    [Theory]
    [InlineData("var psi = new ProcessStartInfo(\"ssh\") { UseShellExecute = false };", 1)]
    [InlineData("var psi = new ProcessStartInfo(\"ssh\")\n{ WorkingDirectory = home };", 0)]
    [InlineData("var psi = new ProcessStartInfo(\"ssh\"); // WorkingDirectory", 1)]
    [InlineData("var a = new ProcessStartInfo(\"ssh\");\nvar b = new ProcessStartInfo(\"git\") { WorkingDirectory = home };", 1)]
    public void Scanner(string source, int expected) => Assert.Equal(expected, StartsWithoutAFolder(source).Count());

    private static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".."));
}

/// <summary>The same with the process really in a folder that is gone. Moving the process needs a collection that runs alone.</summary>
[Collection("ProcessEnvironment")]
public sealed class ProcessInAGoneFolderTests : IDisposable
{
    private readonly string _before = Environment.CurrentDirectory;

    public ProcessInAGoneFolderTests()
    {
        var gone = TestTemp.CreateSubdirectory("gone-folder-").FullName;
        Environment.CurrentDirectory = gone;
        if (!OperatingSystem.IsWindows()) Directory.Delete(gone); // Windows keeps a folder a process stands in
    }

    public void Dispose() => Environment.CurrentDirectory = _before;

    [Fact]
    public async Task AProgramWithNoFolderNamed_StartsAtHome()
    {
        if (OperatingSystem.IsWindows()) return;

        var (stdout, stderr, exit) = await ProcessRunner.RunAsync("/bin/sh",
            ["-c", "pwd -P; [ \"$(pwd -P)\" = \"$(cd \"$1\" && pwd -P)\" ]", "sh", LaunchDirectory.ForChildren()], CancellationToken.None);

        Assert.True(exit == 0, stdout + stderr);
    }

    [Fact]
    public async Task Git_IsStillFound()
    {
        if (OperatingSystem.IsWindows()) return;

        Assert.True(await new GitRpcHandler(new GitService()).IsAvailableAsync(CancellationToken.None));
    }
}
