using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The runtime temp sweep lists only this app's private runtime temp directory, never the shared <c>$TMPDIR</c>. It
/// used to list <c>$TMPDIR</c> and delete <c>dotnet-diagnostic-*</c>, <c>clr-debug-pipe-*</c> and
/// <c>CoreFxPipe_PSHost.*</c> entries by name. That tied an internal process to outside state, and a name match in a
/// shared directory can remove another instance's or another user's live endpoint. This app's processes are launched
/// with <c>TMPDIR</c> pointing at <c>&lt;socket dir&gt;/rt</c> instead, and put the user's own value back at startup.
/// </summary>
public class RuntimeTempPrivateTests : IDisposable
{
    // Short on purpose: <dir>/rt must leave room for an endpoint name in a 107-byte socket path, and a runner's
    // $TMPDIR can be deep enough that nothing under it does. So on Unix this is a 0700 directory directly in /tmp.
    private readonly string _bd = ShortPrivateDirectory();

    private static string ShortPrivateDirectory()
    {
        if (OperatingSystem.IsWindows()) return Directory.CreateTempSubdirectory("btrt").FullName;
        var dir = Path.Combine("/tmp", "btrt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    public void Dispose()
    {
        try { Directory.Delete(_bd, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [SkippableFact]
    public void TheSweep_NeverListsTheSharedTempDirectory()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the sweep runs on Linux only");
        var dir = RuntimeTempSweeper.SweepDirectory();

        Assert.NotEqual(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), dir is null ? null : Path.TrimEndingDirectorySeparator(dir));
        if (dir is not null) Assert.Equal("rt", Path.GetFileName(dir));
    }

    [Fact]
    public void TheRemoteStart_LaunchesTheDaemonWithThePrivateTempDir_AndRestoresItsOwn()
    {
        var script = RemoteConnectionBase.DaemonStartScript("~/.beagle-term/workspace-server", "workspace-server", 10);

        var launch = script.IndexOf("--daemon </dev/null", StringComparison.Ordinal);
        var redirect = script.IndexOf("TMPDIR=\"$_RTD\"; export TMPDIR", StringComparison.Ordinal);
        var restore = script.IndexOf("unset BEAGLE_USER_TMPDIR", StringComparison.Ordinal);
        Assert.True(redirect >= 0 && redirect < launch, "TMPDIR is pointed at $_BD/rt before the launch");
        Assert.True(restore > launch, "the start script's own TMPDIR is restored after the launch");
    }

    [SkippableFact]
    public void TheLaunchScript_PointsTmpdirAtAPrivateDirectory_AndCarriesTheUsersValue()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var output = RunSh(
            $"_BD='{_bd}'; TMPDIR=/user/tmp; " + RemoteConnectionBase.RuntimeTempLaunchScript +
            "echo \"in=$TMPDIR|$BEAGLE_USER_TMPDIR\"; " + RemoteConnectionBase.RuntimeTempRestoreScript +
            "echo \"out=$TMPDIR|${BEAGLE_USER_TMPDIR-none}\"");

        Assert.Contains($"in={_bd}/rt|+/user/tmp", output);
        Assert.Contains("out=/user/tmp|none", output);
        Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(Path.Combine(_bd, "rt")) & (UnixFileMode)0x1FF);
    }

    [SkippableFact]
    public void TheLaunchScript_SaysTheUserHadNoTmpdir_AndUnsetsItAgain()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var output = RunSh(
            $"_BD='{_bd}'; unset TMPDIR; " + RemoteConnectionBase.RuntimeTempLaunchScript +
            "echo \"in=$BEAGLE_USER_TMPDIR\"; " + RemoteConnectionBase.RuntimeTempRestoreScript +
            "echo \"out=${TMPDIR-unset}\"");

        Assert.Contains("in=-", output);
        Assert.Contains("out=unset", output);
    }

    [SkippableFact]
    public void TheLaunchScript_LeavesTmpdirAlone_WhenTheDirectoryIsALink()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_bd, "elsewhere")).FullName;
        var bd = Path.Combine(_bd, "b");
        Directory.CreateDirectory(bd);
        File.CreateSymbolicLink(Path.Combine(bd, "rt"), elsewhere);

        var output = RunSh(
            $"_BD='{bd}'; TMPDIR=/user/tmp; " + RemoteConnectionBase.RuntimeTempLaunchScript + "echo \"in=$TMPDIR\"");

        Assert.Contains("in=/user/tmp", output);
    }

    /// <summary>
    /// The socket directory is a predictable name in <c>/tmp</c> on a host with no runtime directory: another user can make
    /// it a link first. It is checked before anything is made in it, so nothing is made where the link leads.
    /// </summary>
    [SkippableFact]
    public void TheLaunchScript_MakesNothingThroughALinkedSocketDirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_bd, "elsewhere")).FullName;
        var bd = Path.Combine(_bd, "b");
        File.CreateSymbolicLink(bd, elsewhere);

        var output = RunSh($"_BD='{bd}'; TMPDIR=/user/tmp; " + RemoteConnectionBase.RuntimeTempLaunchScript + "echo \"in=$TMPDIR\"");

        Assert.Contains("in=/user/tmp", output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    /// <summary>Whoever can write in the socket directory can swap <c>rt</c> after it was checked: not used then.</summary>
    [SkippableTheory]
    [InlineData("770")]
    [InlineData("707")]
    public void TheLaunchScript_LeavesTmpdirAlone_WhenOthersCanWriteInTheSocketDirectory(string mode)
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var output = RunSh($"_BD='{_bd}'; chmod {mode} \"$_BD\"; TMPDIR=/user/tmp; " + RemoteConnectionBase.RuntimeTempLaunchScript + "echo \"in=$TMPDIR\"");

        Assert.Contains("in=/user/tmp", output);
        Assert.False(Directory.Exists(Path.Combine(_bd, "rt")));
    }

    /// <summary>
    /// A live upgrade starts the successor from a daemon that has the user's <c>TMPDIR</c> back, so its endpoints went to
    /// the shared directory again, upgrade after upgrade. It is started as every launch is, unless the build it starts
    /// would not give the user's value back.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALiveUpgradesSuccessor_IsPointedAtThePrivateDirectory_WhenItKnowsHowToGiveTheUsersBack(bool knows)
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        var install = Directory.CreateDirectory(Path.Combine(_bd, "new")).FullName;
        File.Copy(typeof(RuntimeTempDirectory).Assembly.Location, Path.Combine(install, "BeagleTerm.Core.dll"));
        if (!knows) File.WriteAllText(Path.Combine(install, "BeagleTerm.Core.dll"), "a build from before");
        var settings = RuntimeRootAt(Path.Combine(_bd, "run"));

        var psi = BeagleTerm.SessionServer.SessionServer.AdopterStartInfo(
            ["dotnet", Path.Combine(install, "BeagleTerm.SessionServer.dll"), "--daemon"], "/x/u-1", settings);

        Assert.Equal(knows, psi.Environment.ContainsKey(RuntimeTempDirectory.UserTempVariable));
        if (knows) Assert.Equal(RuntimeTempDirectory.For(settings), psi.Environment["TMPDIR"]);
    }

    private PathSettings RuntimeRootAt(string root) =>
        PathSettings.Resolve(name => name == "BEAGLE_RUNTIME_DIR" ? root : null, null, null, _bd);

    /// <summary>The directory swept is the path rule's own, inside the private runtime root, made 0700.</summary>
    [SkippableFact]
    public void TheSweptDirectory_IsThePrivateRuntimeTempDirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        var root = Path.Combine(_bd, "run");
        var (dir, why) = RuntimeTempAdoption.Settle(RuntimeRootAt(root), RuntimeTempDirectory.Ensure);

        Assert.Null(why);
        Assert.StartsWith(root + Path.DirectorySeparatorChar, dir);
        Assert.Equal("rt", Path.GetFileName(dir));
        Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(dir!) & (UnixFileMode)0x1FF);
    }

    /// <summary>A socket directory too deep for an endpoint name: nothing is swept, and the reason says so.</summary>
    [SkippableFact]
    public void ARuntimeRootTooDeep_SweepsNothing_AndSaysWhy()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        var deep = Path.Combine(_bd, new string('d', 60));
        var (dir, why) = RuntimeTempAdoption.Settle(RuntimeRootAt(deep), _ => throw new InvalidOperationException("nothing is made"));

        Assert.Null(dir);
        Assert.Contains("54-byte endpoint name", why);
    }

    /// <summary>A directory that cannot be made private is not swept.</summary>
    [SkippableFact]
    public void ADirectoryThatCannotBeMadePrivate_IsNotSwept()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        var (dir, why) = RuntimeTempAdoption.Settle(RuntimeRootAt(Path.Combine(_bd, "run")), _ => false);

        Assert.Null(dir);
        Assert.Contains("link or another user's", why);
    }

    [SkippableFact]
    public void ALaunch_IsPointedAtThePrivateDirectory_WithTheUsersValueCarried()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        var env = new Dictionary<string, string?> { ["TMPDIR"] = "/user/tmp" };
        var dir = RuntimeTempDirectory.ApplyTo(env, RuntimeRootAt(Path.Combine(_bd, "run")));

        Assert.NotNull(dir);
        Assert.Equal(dir, env["TMPDIR"]);
        Assert.Equal("+/user/tmp", env[RuntimeTempDirectory.UserTempVariable]);

        // A launch that already carries a redirect keeps it: the user's value is never overwritten with the private one.
        Assert.Null(RuntimeTempDirectory.ApplyTo(env, RuntimeRootAt(Path.Combine(_bd, "run"))));
        Assert.Equal("+/user/tmp", env[RuntimeTempDirectory.UserTempVariable]);
    }

    /// <summary>
    /// The PTY host is one of this app's processes too: started without the redirect, its endpoints went to the shared
    /// <c>$TMPDIR</c>, which nothing sweeps any more.
    /// </summary>
    [SkippableFact]
    public void ThePtyHostLaunch_IsPointedAtThePrivateDirectory()
    {
        Skip.If(OperatingSystem.IsWindows(), "no runtime temp endpoints on Windows");
        var settings = RuntimeRootAt(Path.Combine(_bd, "run"));
        var options = new BeagleTerm.SessionServer.PtyHost.PtyHostRouting.Options(
            Path.Combine(_bd, "bpty.sock"), _bd, Path.Combine(_bd, "install"), null, []);

        var psi = BeagleTerm.SessionServer.PtyHost.PtyHostRouting.StartInfo(options, _bd, settings);

        Assert.Equal(RuntimeTempDirectory.For(settings), psi.Environment["TMPDIR"]);
        Assert.True(psi.Environment.ContainsKey(RuntimeTempDirectory.UserTempVariable));

        // A plain name is found through TMPDIR by both ends (CoreFxPipe_<name>): the host keeps the daemon's.
        var plain = BeagleTerm.SessionServer.PtyHost.PtyHostRouting.StartInfo(options with { PipeName = "bpty-plain" }, _bd, settings);
        Assert.False(plain.Environment.ContainsKey(RuntimeTempDirectory.UserTempVariable));
    }

    /// <summary>
    /// <c>--ps-host</c> sets PSHOME before <see cref="RuntimeTempAdoption.AtStartup"/>, which runs the PowerShell SDK's
    /// pipe-server static constructor and so loads the SDK (AGENTS.md: PSHOME before any SDK call). The daemon's mode
    /// already did. Read from the source: the modes are top-level statements no test can call in-process.
    /// </summary>
    [SkippableTheory]
    [InlineData("RunPsHostAsync")]
    [InlineData("RunDaemonAsync")]
    [InlineData("RunLocalAsync")]
    public void PowerShellIsConfigured_BeforeTheRuntimeTempAdoption(string mode)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BeagleTerm.sln"))) root = root.Parent;
        Skip.If(root is null, "the source tree is not beside the tests");
        var program = File.ReadAllText(Path.Combine(root!.FullName, "src", "BeagleTerm.SessionServer", "Program.cs"));
        var start = program.IndexOf($" {mode}(string[] args)", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{mode} not found");
        var body = program[start..program.IndexOf("\n}", start, StringComparison.Ordinal)];

        var configure = body.IndexOf("ConfigurePowerShellSdk();", StringComparison.Ordinal);
        var adoption = body.IndexOf("RuntimeTempAdoption.AtStartup(", StringComparison.Ordinal);
        Assert.True(configure >= 0 && adoption >= 0, $"{mode} calls both");
        Assert.True(configure < adoption, $"{mode} adopts the runtime temp directory before PSHOME is set");
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("-", true, null)]
    [InlineData("+/home/u/tmp", true, "/home/u/tmp")]
    [InlineData("+", true, "")]
    [InlineData("/no/prefix", false, null)]
    public void TheUsersTmpdir_IsReadBackExactly(string? marker, bool carried, string? userTemp)
    {
        Assert.Equal(carried, RuntimeTempDirectory.ParseUserTemp(marker, out var got));
        Assert.Equal(userTemp, got);
    }

    private static string RunSh(string script)
    {
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds), "sh did not exit");
        return stdout.Result + stderr.Result;
    }
}

/// <summary>PowerShell's host pipe is turned off with its own switch, and the switch is taken back for the children.</summary>
[Collection("ProcessEnvironment")]
public class RuntimeTempPowerShellPipeTests
{
    [Fact]
    public void TheOptOut_IsTakenBack_AfterThePipeServerIsSettled()
    {
        var before = Environment.GetEnvironmentVariable(RuntimeTempAdoption.PowerShellOptOutVariable);
        var keep = Environment.GetEnvironmentVariable(RuntimeTempAdoption.PowerShellHostPipeVariable);
        try
        {
            Environment.SetEnvironmentVariable(RuntimeTempAdoption.PowerShellHostPipeVariable, null);
            Assert.True(RuntimeTempAdoption.TurnOffPowerShellHostPipe());
            Assert.Equal(before, Environment.GetEnvironmentVariable(RuntimeTempAdoption.PowerShellOptOutVariable));

            Environment.SetEnvironmentVariable(RuntimeTempAdoption.PowerShellHostPipeVariable, "on");
            Assert.False(RuntimeTempAdoption.TurnOffPowerShellHostPipe());
        }
        finally
        {
            Environment.SetEnvironmentVariable(RuntimeTempAdoption.PowerShellHostPipeVariable, keep);
        }
    }

    /// <summary>The switch's name is the one PowerShell's pipe server reads (the field it sets is still there).</summary>
    [Fact]
    public void ThePipeServer_StillHasTheSwitch()
    {
        var field = typeof(System.Management.Automation.Remoting.RemoteSessionNamedPipeServer).GetField(
            "IPCNamedPipeServerEnabled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(field);
    }
}
