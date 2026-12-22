using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Utilities;

/// <summary>
/// A browser test never starts a real agent CLI (<see cref="AgentStandIns"/>). A backlog spec did: the daemon
/// takes the login shell's PATH, so the installed <c>agy</c>, signed in as the machine's owner, came before
/// the stand-in. The files here are stubs in a temp directory; no real CLI is looked for or started.
/// </summary>
public sealed class AgentStandInsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("beagle-stand-ins").FullName;
    private string Shims => Path.Combine(_root, "shims");
    private string Stubs => Path.Combine(_root, "stubs");
    private string Installed => Path.Combine(_root, "installed");
    private string Fakes => Path.Combine(_root, "fakes");
    private string Log => Path.Combine(_root, "log", "e2e.log");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private AgentStandIns Guard(string? real = null, bool isDefaultInstance = false) => AgentStandIns.From(name => name switch
    {
        AgentStandIns.GuardVariable => Stubs,
        AgentStandIns.ShimsVariable => Shims,
        AgentStandIns.DirectoriesVariable => Fakes,
        AgentStandIns.RealAgentsVariable => real,
        AgentStandIns.RefusalsVariable => Log,
        _ => null,
    }, isDefaultInstance);

    private static string Write(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".cmd" : name);
        File.WriteAllText(file, OperatingSystem.IsWindows() ? "@exit /b 0\r\n" : "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    [Fact]
    public void AnInstalledAgent_IsPassedOver_AndAStandInIsFound()
    {
        Write(Installed, "agy");
        var shim = Write(Shims, "agy");
        var fake = Write(Fakes, "agy");

        Assert.Null(AgentExecutableResolver.FindInDirectory("agy", Installed, Guard()));
        Assert.Equal(shim, AgentExecutableResolver.FindInDirectory("agy", Shims, Guard()), ignoreCase: true);
        Assert.Equal(fake, AgentExecutableResolver.FindInDirectory("agy", Fakes, Guard()), ignoreCase: true);
        // Not an agent: found wherever it is.
        Assert.NotNull(AgentExecutableResolver.FindInDirectory("htop", Path.GetDirectoryName(Write(Installed, "htop"))!, Guard()));
    }

    [Fact]
    public void ASpawnOfAnInstalledAgentByItsPath_IsRefused_AndRecorded()
    {
        var installed = Write(Installed, "claude");

        var ex = Assert.Throws<AgentStandInMissingException>(() => SpawnCommandResolver.Resolve(installed, null, null, Guard()));

        Assert.Equal("no-stand-in", ex.Reason);
        Assert.Equal(AgentStandIns.MessageFor("claude"), ex.Message);
        Assert.DoesNotContain(_root, ex.Message);
        var fields = Assert.Single(File.ReadAllLines(Log)).Split('\t');
        Assert.Equal(["claude", ex.Message], fields[1..]);
    }

    [Fact]
    public void AStandIn_Starts_AndRecordsNothing()
    {
        var shim = Write(Shims, "claude");
        Assert.Equal(shim, SpawnCommandResolver.Resolve(shim, null, null, Guard()));
        Assert.False(File.Exists(Log));
    }

    [Theory]
    [InlineData("codex")] // still bare after the search: no stand-in
    [InlineData("/usr/local/bin/codex")]
    [InlineData(@"C:\tools\Codex.CMD")]
    public void ANameWithNoStandIn_IsRefused(string executable) =>
        Assert.Equal(AgentStandIns.MessageFor("codex"), Guard().Refuse(executable));

    [Theory]
    [InlineData("node")]
    [InlineData("/usr/bin/claude-monitor")]
    [InlineData("pwsh")]
    public void AnythingElse_Starts(string executable) => Assert.Null(Guard().Refuse(executable));

    [Fact]
    public void ADirectoryThatOnlyStartsLikeAStandInOne_AllowsNothing() =>
        Assert.NotNull(Guard().Refuse(Path.Combine(Shims + "-old", "agy")));

    [Fact]
    public void OptingInByName_AllowsThatAgentOnly()
    {
        var guard = Guard(real: "opencode, agy");
        Assert.Null(guard.Refuse(Write(Installed, "opencode")));
        Assert.Null(guard.Refuse(Write(Installed, "agy")));
        Assert.NotNull(guard.Refuse(Write(Installed, "claude")));
    }

    [Fact]
    public void ARefusingStub_IsNeverAnAnswer_EvenOptedIn()
    {
        Write(Stubs, "opencode");
        Assert.Null(AgentExecutableResolver.FindInDirectory("opencode", Stubs, Guard()));
        Assert.Null(AgentExecutableResolver.FindInDirectory("opencode", Stubs, Guard(real: "opencode")));
    }

    [Fact]
    public void TheStandInsLeadThePath_ThenTheStubs_EachOnce()
    {
        var path = string.Join(Path.PathSeparator, Installed, Shims, "/usr/bin");
        Assert.Equal(string.Join(Path.PathSeparator, Shims, Stubs, Installed, "/usr/bin"), Guard().LeadPath(path));
    }

    [Fact]
    public void OffWithoutItsVariable_AndAlwaysOffOnTheDefaultInstance()
    {
        var installed = Write(Installed, "claude");
        foreach (var guard in new[] { AgentStandIns.From(_ => null, false), Guard(isDefaultInstance: true) })
        {
            Assert.False(guard.Enabled);
            Assert.Null(guard.Refuse(installed));
            Assert.True(guard.MayResolveTo(installed));
            Assert.Equal("/usr/bin", guard.LeadPath("/usr/bin"));
        }
    }
}
