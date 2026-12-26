using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>The fixer's setting and its start (FleetFixer). When it is told, and when the user is: tests/Statewalk/models/disk-fixer.kdl.</summary>
public sealed class FleetFixerTests
{
    [Fact]
    public void TheSetting_IsReadWhole()
    {
        var (fixer, problem) = FleetFixer.Parse("fixer {\n    command \"~/bin/make-room\"\n    args \"--quiet\" \"a b\"\n    minutes 45\n}\n");
        Assert.Null(problem);
        Assert.Equal("~/bin/make-room", fixer!.Command);
        Assert.Equal(["--quiet", "a b"], fixer.Args);
        Assert.Equal(TimeSpan.FromMinutes(45), fixer.Time);
        Assert.Equal(TimeSpan.FromMinutes(30), FleetFixer.Parse("fixer { command \"x\"; }").Fixer!.Time);
    }

    [Theory]
    [InlineData("fixer {")]
    [InlineData("fixer { minutes 30; }")]
    [InlineData("fixer { command \"\"; }")]
    [InlineData("fixer { command \"x\"; minutes 14; }")]
    [InlineData("fixer { command \"x\" \"--dry-run\"; }")]
    [InlineData("fixer { command \"x\"; arg \"--dry-run\"; }")]
    [InlineData("fixer { command \"x\"; args \"a\"; args \"b\"; }")]
    [InlineData("fixer { command \"x\"; args dry-run=1; }")]
    [InlineData("fixer command=\"x\" args=\"--dry-run\"")]
    [InlineData("fixer { command \"x\"; minutes 241; }")]
    [InlineData("fixer { command \"x\"; minutes \"soon\"; }")]
    [InlineData("fixer { command \"x\"; args 1; }")]
    [InlineData("fixer { command \"x\"; }\nfixer { command \"y\"; }")]
    [InlineData("addon \"x\" { command \"x\"; }")]
    public void ASettingWithAMistake_IsAProblem_AndNoFixer(string text)
    {
        var (fixer, problem) = FleetFixer.Parse(text);
        Assert.Null(fixer);
        Assert.StartsWith("fleet-fixer.kdl", problem);
    }

    [Fact]
    public void NoFile_IsNoFixer_AndNoProblem()
    {
        using var dir = TestTempDir.Create("fixer-none");
        Assert.Equal((null, null), FleetFixer.Read(dir.File("fleet-fixer.kdl")));
        File.WriteAllText(dir.File("fleet-fixer.kdl"), "// none yet\n");
        Assert.Equal((null, null), FleetFixer.Read(dir.File("fleet-fixer.kdl")));
        File.WriteAllText(dir.File("large.kdl"), new string(' ', 70_000));
        Assert.Contains("larger than", FleetFixer.Read(dir.File("large.kdl")).Problem);
    }

    [SkippableFact]
    public async Task TheProgram_ReadsTheFinding_AndItsExitCodeCounts()
    {
        Skip.If(OperatingSystem.IsWindows(), "the program is a shell script");
        using var dir = TestTempDir.Create("fixer-run");
        // More output than a pipe holds, and an argument a shell would act on.
        await File.WriteAllTextAsync(dir.File("fix"), "#!/bin/sh\ncat > \"$1\"\nhead -c 300000 /dev/zero\nexit 7\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir.File("fix"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var fixer = new FleetFixer(dir.File("fix"), [dir.File("got $(id)")], TimeSpan.FromMinutes(30));
        var finding = fixer.Finding("runner-a", [new DiskShortage("/", Files: true, Temp: false, InMemory: false, 5, 1000)], [("/x/ü `id`", 12)]);
        Assert.Equal(7, await fixer.Launch(fixer.Program()!, finding)!.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(finding, await File.ReadAllTextAsync(dir.File("got $(id)")));
    }

    [Fact]
    public void AProgramThatIsNotThere_IsNotStarted()
    {
        using var dir = TestTempDir.Create("fixer-gone");
        var fixer = new FleetFixer(dir.File("gone"), [], TimeSpan.FromMinutes(30));
        Assert.Null(fixer.Program());
        Assert.Null(fixer.Start("{}"));
    }

    /// <summary>It is there and could run; only the gate, closed for this assembly, keeps it from starting.</summary>
    [Fact]
    public void ADaemonOfATest_DoesNotStartIt()
    {
        var fixer = new FleetFixer(Environment.ProcessPath!, ["--version"], TimeSpan.FromMinutes(30));
        Assert.NotNull(fixer.Program());
        var before = FleetToolGate.Refusals;
        Assert.Null(fixer.Start("{}"));
        Assert.True(FleetToolGate.Refusals > before);
    }
}
