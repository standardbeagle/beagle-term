using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The per-session environment store and the launcher hand-off (production-readiness B10), without
/// a runspace. None of these write the process environment: <see cref="SessionEnvironment.WriteThrough"/>
/// is off unless a host is being constructed.
/// </summary>
public class SessionEnvironmentTests
{
    [Fact]
    public void ASessionValueShadowsTheProcess_AndNeverReachesIt()
    {
        var env = new SessionEnvironment();
        env.Set("BEAGLE_B10_UNIT", "session");

        Assert.Equal("session", env.Get("BEAGLE_B10_UNIT"));
        Assert.Equal("session", env.Snapshot()["BEAGLE_B10_UNIT"]);
        Assert.Equal("session", env.GetOverrides()["BEAGLE_B10_UNIT"]);
        Assert.Null(Environment.GetEnvironmentVariable("BEAGLE_B10_UNIT"));
    }

    [Fact]
    public void RemovingAProcessVariableHidesItFromThisSessionOnly()
    {
        var name = new[] { "PATH", "Path" }.First(n => Environment.GetEnvironmentVariable(n) is not null);
        var env = new SessionEnvironment();
        var other = new SessionEnvironment();

        env.Remove(name);

        Assert.Null(env.Get(name));
        Assert.False(env.Snapshot().ContainsKey(name));
        Assert.Null(env.SnapshotOverlay()[name]);
        Assert.False(env.GetOverrides().ContainsKey(name));
        Assert.NotNull(other.Get(name));
        Assert.NotNull(Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public void AnEmptyValueRemoves_AsItDoesForTheProcessEnvironment()
    {
        var env = new SessionEnvironment();
        env.Set("BEAGLE_B10_EMPTY", "x");
        env.Set("BEAGLE_B10_EMPTY", "");
        Assert.Null(env.Get("BEAGLE_B10_EMPTY"));
        Assert.False(env.Snapshot().ContainsKey("BEAGLE_B10_EMPTY"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("A=B")]
    [InlineData("A\0B")]
    public void AnInvalidNameIsRefused(string name)
    {
        var env = new SessionEnvironment();
        Assert.False(SessionEnvironment.IsValidName(name));
        Assert.Throws<ArgumentException>(() => env.Set(name, "x"));
        Assert.Throws<ArgumentException>(() => env.Remove(name));
        Assert.Null(env.Get(name));
    }

    [Fact]
    public void TwoSessionsHoldDistinctValuesForOneName()
    {
        var a = new SessionEnvironment();
        var b = new SessionEnvironment();
        Parallel.For(0, 200, i =>
        {
            a.Set("BEAGLE_B10_PAR", "A" + i);
            b.Set("BEAGLE_B10_PAR", "B" + i);
            Assert.StartsWith("A", a.Get("BEAGLE_B10_PAR"));
            Assert.StartsWith("B", b.Get("BEAGLE_B10_PAR"));
        });
        Assert.Null(Environment.GetEnvironmentVariable("BEAGLE_B10_PAR"));
    }

    [Fact]
    public void OnlyRealChangesRouteNativeCommandsThroughTheLauncher()
    {
        var env = new SessionEnvironment();
        Assert.False(env.DiffersFromProcess);

        // A save-and-restore leaves the process's own value: nothing to pass on.
        var pathName = new[] { "PATH", "Path" }.First(n => Environment.GetEnvironmentVariable(n) is not null);
        env.Set(pathName, Environment.GetEnvironmentVariable(pathName));
        Assert.False(env.DiffersFromProcess);
        Assert.False(env.OverridesSearchPath);

        env.Set("PWD", "/somewhere");
        // ps-bash's cd bookkeeping alone does not cost a process start on Windows.
        Assert.Equal(!OperatingSystem.IsWindows(), env.DiffersFromProcess);

        env.Set("BEAGLE_B10_DIFF", "x");
        Assert.True(env.DiffersFromProcess);
    }

    [Fact]
    public void ABareNameResolvesAgainstTheSessionsPath()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-b10-path-").FullName;
        try
        {
            var tool = Path.Combine(dir, OperatingSystem.IsWindows() ? "b10only.cmd" : "b10only");
            File.WriteAllText(tool, "");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var env = new SessionEnvironment();
            Assert.Null(env.ResolveExecutable("b10only"));

            env.Set("PATH", dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
            Assert.True(env.OverridesSearchPath);
            // PATHEXT's casing on Windows, whose file names are case-insensitive.
            Assert.Equal(tool, env.ResolveExecutable("b10only"), ignoreCase: OperatingSystem.IsWindows());
            Assert.Null(env.ResolveExecutable(Path.Combine(dir, "b10only")));
            Assert.Null(env.ResolveExecutable("b10-missing"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- tickets and the launcher's command line ------------------------------------------

    [Fact]
    public void ATicketPathNamesItsToken_AndNothingElseDoes()
    {
        const string token = "0123456789abcdef01234567";
        Assert.Equal(token, SessionEnvironmentTickets.TokenFromProgramPath(
            $@"C:\app\beagle-ticket-{token}\..\BeagleTerm.SessionServer.exe"));
        Assert.Equal(token, SessionEnvironmentTickets.TokenFromProgramPath(
            $"/opt/app/beagle-ticket-{token}/../BeagleTerm.SessionServer"));

        Assert.Null(SessionEnvironmentTickets.TokenFromProgramPath(@"C:\app\BeagleTerm.SessionServer.exe"));
        Assert.Null(SessionEnvironmentTickets.TokenFromProgramPath(@"C:\app\beagle-ticket-0123\..\x.exe"));
        Assert.Null(SessionEnvironmentTickets.TokenFromProgramPath($@"C:\app\beagle-ticket-{token}0\..\x.exe"));
        Assert.Null(SessionEnvironmentTickets.TokenFromProgramPath($@"C:\app\beagle-ticket-{token}"));
    }

    [Fact]
    public void AWindowsTicketIsReadOnce()
    {
        if (!OperatingSystem.IsWindows()) return; // the Unix hand-off is a script, covered by the integration tests
        var launcher = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.exe");
        var ticket = new SessionEnvironmentTickets.Ticket(@"C:\Windows\System32\cmd.exe", true,
            new Dictionary<string, string> { ["BEAGLE_B10"] = "v" }, ["DROPPED"]);

        var programPath = SessionEnvironmentTickets.WriteWindowsTicket(launcher, ticket);
        // The launcher itself, reached through the ticket's junction, by a path a lookup leaves alone.
        Assert.Equal(programPath, Path.GetFullPath(programPath));
        Assert.True(File.Exists(programPath), programPath);
        var token = SessionEnvironmentTickets.TokenFromProgramPath(programPath)!;

        var taken = SessionEnvironmentTickets.TakeWindowsTicket(token);
        Assert.NotNull(taken);
        Assert.Equal(ticket.Target, taken.Target);
        Assert.True(taken.Legacy);
        Assert.Equal("v", taken.Set["BEAGLE_B10"]);
        Assert.Equal(["DROPPED"], taken.Unset);
        Assert.Null(SessionEnvironmentTickets.TakeWindowsTicket(token));

        // Released as a link: the junction goes, the launcher's directory stays.
        SessionEnvironmentTickets.ReleaseWindowsTicket(token);
        Assert.False(Directory.Exists(Path.GetDirectoryName(programPath)));
        Assert.True(File.Exists(launcher));
    }

    /// <summary>
    /// ps-bash runs a program a terminal-hosting runspace starts through Invoke-BashNative, which
    /// looks the path up again — and a lookup normalizes <c>dir\beagle-ticket-…\..\exe</c> back to the
    /// bare launcher, which then ran without its ticket and printed its usage instead of the command
    /// (session-environment-isolation E2E). A ticket path must survive that normalization.
    /// </summary>
    [Fact]
    public void AWindowsTicketPathSurvivesNormalization()
    {
        if (!OperatingSystem.IsWindows()) return;
        var launcher = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.exe");
        var programPath = SessionEnvironmentTickets.WriteWindowsTicket(launcher,
            new SessionEnvironmentTickets.Ticket(@"C:\Windows\System32\cmd.exe", true, [], []));
        var token = SessionEnvironmentTickets.TokenFromProgramPath(programPath)!;
        try
        {
            Assert.Equal(token, SessionEnvironmentTickets.TokenFromProgramPath(Path.GetFullPath(programPath)));
        }
        finally
        {
            SessionEnvironmentTickets.TakeWindowsTicket(token);
            SessionEnvironmentTickets.ReleaseWindowsTicket(token);
        }
    }

    [Fact]
    public void AJunctionNamesItsTargetTwice_AsTheMountPointLayoutRequires()
    {
        var buffer = WindowsJunction.MountPointBuffer(@"C:\app");
        var substitute = System.Text.Encoding.Unicode.GetBytes(@"\??\C:\app");
        var print = System.Text.Encoding.Unicode.GetBytes(@"C:\app");

        Assert.Equal(0xA0000003u, BitConverter.ToUInt32(buffer, 0));
        Assert.Equal(8 + substitute.Length + 2 + print.Length + 2, BitConverter.ToUInt16(buffer, 4));
        Assert.Equal(0, BitConverter.ToUInt16(buffer, 8));
        Assert.Equal(substitute.Length, BitConverter.ToUInt16(buffer, 10));
        Assert.Equal(substitute.Length + 2, BitConverter.ToUInt16(buffer, 12));
        Assert.Equal(print.Length, BitConverter.ToUInt16(buffer, 14));
        Assert.Equal(substitute, buffer[16..(16 + substitute.Length)]);
        Assert.Equal(print, buffer[(16 + substitute.Length + 2)..^2]);
        Assert.Equal(buffer.Length, 8 + 8 + substitute.Length + 2 + print.Length + 2);
    }

    [Theory]
    [InlineData("\"C:\\a b\\x.exe\" -y \"z w\"", "C:\\a b\\x.exe", " -y \"z w\"")]
    [InlineData("C:\\a\\x.exe -y", "C:\\a\\x.exe", " -y")]
    [InlineData("C:\\a\\x.exe", "C:\\a\\x.exe", "")]
    [InlineData("\"C:\\a\\x.exe\"", "C:\\a\\x.exe", "")]
    public void TheProgramTokenIsSplitAsCreateProcessReadsIt(string commandLine, string program, string arguments)
    {
        var (actualProgram, actualArguments) = SessionEnvironmentLauncher.SplitProgram(commandLine);
        Assert.Equal(program, actualProgram);
        Assert.Equal(arguments, actualArguments);
    }

    [Fact]
    public void LegacyArgumentsAreRequotedAsPowerShellQuotesThemForCmd()
    {
        Assert.Equal("/c \"echo %X%\"", SessionEnvironmentLauncher.LegacyArguments(["/c", "echo %X%"]));
        Assert.Equal("/c exit 4", SessionEnvironmentLauncher.LegacyArguments(["/c", "exit", "4"]));
        Assert.Equal("a \"b c\\\\\"", SessionEnvironmentLauncher.LegacyArguments(["a", "", "b c\\"]));
    }

    [Fact]
    public void AGuiImageIsToldApartFromAConsoleOne()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.True(SessionEnvironmentLauncher.IsGuiExecutable(Path.Combine(system, "notepad.exe")));
        Assert.False(SessionEnvironmentLauncher.IsGuiExecutable(Path.Combine(system, "cmd.exe")));
        Assert.False(SessionEnvironmentLauncher.IsGuiExecutable(Path.Combine(system, "does-not-exist.exe")));
    }
}

/// <summary>
/// Compares two reads of the process's PSModulePath, which every PowerShell host a parallel test opens
/// rewrites: run alone, or a host opening between the reads fails it (it did, once in a gate run).
/// </summary>
[Collection("ProcessEnvironment")]
public class SessionEnvironmentProcessReadTests
{
    [Fact]
    public void PSModulePathIsReadFromTheProcess_BecauseModuleDiscoveryReadsItThere()
        => Assert.Equal(Environment.GetEnvironmentVariable("PSModulePath"), new SessionEnvironment().Get("PSModulePath"));
}
