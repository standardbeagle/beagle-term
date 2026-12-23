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

    /// <summary>The folder given to the child does not help the lookup of a bare name (<see cref="LaunchDirectory.Program"/>).</summary>
    [Fact]
    public void ABareProgramName_IsNeverLookedUpInTheCurrentFolder()
    {
        var bad = Sources(["src/BeagleTerm.Core", "src/BeagleTerm.Services", "src/BeagleTerm.SessionServer", "tests/BeagleTerm.Tests"], ExemptTests)
            .SelectMany(f => BareNames(File.ReadAllText(f)).Select(n => $"{Path.GetRelativePath(RepoRoot(), f)}: {n}"))
            .ToList();

        Assert.True(bad.Count == 0, "Use LaunchDirectory.Program(name):\n" + string.Join('\n', bad));
    }

    /// <summary>Literal names only; a name held in a variable is the caller's to resolve.</summary>
    private static IEnumerable<string> BareNames(string source) =>
        Regex.Matches(SourceStrippers.CSharp(source).Code,
                @"(?:ProcessStartInfo\(|\bProcess\.Start\(|(?:ProcessStartInfo\b[^;]{0,400}?|\.)\bFileName\s*=\s*)""(?![\w.-]+\.exe"")([\w.-]+)""")
            .Select(m => m.Groups[1].Value);

    [Theory]
    [InlineData("new ProcessStartInfo(\"git\", args)", "git")]
    [InlineData("Process.Start(\"python3.12\", args)", "python3.12")]
    [InlineData("new ProcessStartInfo\n{\n    FileName = \"tar\",\n}", "tar")]
    [InlineData("psi.FileName = \"pwsh\";", "pwsh")]
    [InlineData("new ProcessStartInfo(\"/bin/sh\")", null)]
    [InlineData("new ProcessStartInfo(\"cmd.exe\")", null)]
    [InlineData("new ProcessStartInfo(LaunchDirectory.Program(\"git\"))", null)]
    [InlineData("new { FileName = \"file\" }", null)]
    public void BareNameScanner(string source, string? expected) => Assert.Equal(expected, BareNames(source).SingleOrDefault());

    private static IEnumerable<string> Sources(string[] folders, string[] exempt) => folders
        .SelectMany(p => Directory.EnumerateFiles(Path.Combine(RepoRoot(), p), "*.cs", SearchOption.AllDirectories))
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !exempt.Contains(Path.GetFileName(f)));

    private static List<string> StartsWithoutAFolder(string[] folders, string[] exempt) => Sources(folders, exempt)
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
        if (OperatingSystem.IsWindows()) return; // keeps a folder a process stands in
        try
        {
            Environment.CurrentDirectory = gone;
            Directory.Delete(gone);
        }
        catch
        {
            Environment.CurrentDirectory = _before;
            throw;
        }
    }

    public void Dispose() => Environment.CurrentDirectory = _before;

    [SkippableFact]
    public async Task AProgramWithNoFolderNamed_StartsAtHome()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows keeps a folder a process stands in.");

        var (stdout, stderr, exit) = await ProcessRunner.RunAsync("/bin/sh",
            ["-c", "pwd -P; [ \"$(pwd -P)\" = \"$(cd \"$1\" && pwd -P)\" ]", "sh", LaunchDirectory.ForChildren()], CancellationToken.None);

        Assert.True(exit == 0, stdout + stderr);
    }

    /// <summary>A program that is on no PATH is "not found" to its caller, as anywhere else.</summary>
    [SkippableFact]
    public void AProgramThatIsNotInstalled_IsReportedAsThat()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows keeps a folder a process stands in.");

        Assert.Throws<System.ComponentModel.Win32Exception>(() => System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(LaunchDirectory.Program("beagle-no-such-program")) { WorkingDirectory = "/" }));
    }

    [SkippableFact]
    public async Task Git_IsStillFound()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows keeps a folder a process stands in.");

        Assert.True(await new GitRpcHandler(new GitService()).IsAvailableAsync(CancellationToken.None));
    }
}
