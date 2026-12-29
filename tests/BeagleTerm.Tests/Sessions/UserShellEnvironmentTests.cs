using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The user's shell environment, probed once per daemon and applied to its process.
///
/// <para>
/// Motivating case (2026-11-12): <c>cdsp</c> on a WSL desktop failed with
/// <c>/usr/bin/env: 'claude': No such file or directory</c>. The daemon is launched with
/// <c>wsl.exe -e sh -c</c>, so its PATH is the bare non-interactive one; <c>~/.local/bin</c> comes
/// from <c>~/.bashrc</c>. The login-shell probe that should have supplied it gave up after 5s while
/// running beside the cold PowerShell prewarm (measured 5.8s), and its null was cached for the
/// daemon's life — so every child of every session had the bare PATH, silently.
/// </para>
///
/// These pin: a failure is retried after a bounded backoff and a success is kept; a caller's
/// budget does not cancel the probe; what is applied never overrides the daemon's own wiring and
/// never drops a PATH entry the daemon started with; and the report is read past rc-file noise.
/// Each test builds its own <see cref="UserShellEnvironment.Prober"/>, so nothing here touches the
/// process-wide one a parallel session test may be reading.
/// </summary>
public sealed class UserShellEnvironmentTests
{
    private static readonly IReadOnlyDictionary<string, string> Reported =
        new Dictionary<string, string> { ["PATH"] = "/home/u/.local/bin:/usr/bin" };

    private static UserShellEnvironment.ProbeResult Ok() => new(Reported, null);
    private static UserShellEnvironment.ProbeResult TimedOut() => new(null, "the shell did not answer within 30s");

    [Fact]
    public void AFailedProbe_IsRetriedAfterTheBackoff_AndASuccessIsKept()
    {
        var now = new DateTime(2026, 11, 12, 12, 0, 0, DateTimeKind.Utc);
        var calls = 0;
        var prober = new UserShellEnvironment.Prober(
            _ => ++calls == 1 ? TimedOut() : Ok(), () => now, applicable: true);

        Assert.Null(prober.WaitFor(TestTimeouts.Hang, null));          // probe 1: fails
        Assert.Equal(UserShellEnvironment.Status.Failed, prober.CurrentStatus);
        Assert.Contains("did not answer", prober.LastFailure);

        Assert.Null(prober.WaitFor(TestTimeouts.Hang, null));          // within backoff: not asked
        Assert.Equal(1, calls);

        now += UserShellEnvironment.FailedProbeBackoff;                       // backoff elapsed
        var snapshot = prober.WaitFor(TestTimeouts.Hang, null);         // probe 2: succeeds
        Assert.Equal("/home/u/.local/bin:/usr/bin", snapshot?.Path);
        Assert.Equal(UserShellEnvironment.Status.Ready, prober.CurrentStatus);
        Assert.Null(prober.LastFailure);

        Assert.Same(snapshot, prober.WaitFor(TestTimeouts.Hang, null)); // kept, never asked again
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ACallerThatStopsWaiting_DoesNotStopTheProbe()
    {
        // The old probe died at its own 5s deadline and took the answer with it. Now a session that
        // cannot wait longer starts without the report, and the report still lands for the daemon.
        using var release = new ManualResetEventSlim();
        var prober = new UserShellEnvironment.Prober(_ =>
        {
            release.Wait(TestTimeouts.Hang);
            return Ok();
        }, applicable: true);

        Assert.Null(prober.WaitFor(TimeSpan.FromMilliseconds(50), null));
        Assert.Equal(UserShellEnvironment.Status.Pending, prober.CurrentStatus);

        release.Set();
        Assert.Equal("/home/u/.local/bin:/usr/bin",
            prober.StartProbe(null).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult()?.Path);
        Assert.Equal(UserShellEnvironment.Status.Ready, prober.CurrentStatus);
    }

    [Fact]
    public void ConcurrentCallers_ShareOneProbe()
    {
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var prober = new UserShellEnvironment.Prober(_ =>
        {
            Interlocked.Increment(ref calls);
            release.Wait(TestTimeouts.Hang);
            return Ok();
        }, applicable: true);

        var first = prober.StartProbe(null);
        var second = prober.StartProbe(null);
        Assert.Same(first, second);
        release.Set();
        Assert.True(first.Wait(TestTimeouts.Hang));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void OnReady_RunsForAReportThatLandsLater_AndForOneAlreadyThere()
    {
        var prober = new UserShellEnvironment.Prober(_ => Ok(), applicable: true);
        var applied = new List<string?>();
        prober.OnReady(s => applied.Add(s.Path));
        Assert.Empty(applied);                                   // nothing reported yet

        Assert.True(prober.StartProbe(null).Wait(TestTimeouts.Hang));
        Assert.Single(applied);                                  // applied when it landed

        var late = new List<string?>();
        prober.OnReady(s => late.Add(s.Path));                   // registered after the report
        Assert.Single(late);
    }

    [Fact]
    public void WhereThereAreNoRcFiles_NothingIsProbed()
    {
        var calls = 0;
        var prober = new UserShellEnvironment.Prober(_ => { calls++; return Ok(); }, applicable: false);
        Assert.Null(prober.WaitFor(TimeSpan.FromSeconds(1), null));
        Assert.Equal(UserShellEnvironment.Status.NotApplicable, prober.CurrentStatus);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ApplyTo_AddsRcExports_ButNeverOverridesTheDaemonsOwnVariables()
    {
        var sep = Path.PathSeparator;
        var env = new Dictionary<string, string?>
        {
            ["PATH"] = $"/usr/bin{sep}/usr/lib/wsl/lib",
            ["BEAGLETERM_INSTANCE"] = "dev",
            ["LANG"] = "C.UTF-8",
        };
        var snapshot = new UserShellEnvironment.Snapshot(new Dictionary<string, string>
        {
            ["PATH"] = $"/home/u/.local/bin{sep}/usr/bin",
            ["NVM_DIR"] = "/home/u/.nvm",                 // an rc export the daemon lacks: added
            ["LANG"] = "en_US.UTF-8",                     // the daemon has one: kept
            ["BEAGLETERM_INSTANCE"] = "default",          // daemon wiring: never moved by an rc file
            ["XDG_RUNTIME_DIR"] = "/run/user/1000",       // decides the socket directory: never copied
            ["PS1"] = "$ ", ["SHLVL"] = "2", ["PWD"] = "/home/u", ["_"] = "/usr/bin/env",
            ["BASH_VERSION"] = "5.2",
        }, "/bin/bash", TimeSpan.Zero);

        var changed = UserShellEnvironment.ApplyTo(snapshot, n => env.GetValueOrDefault(n), (n, v) => env[n] = v);

        Assert.Equal(["PATH", "NVM_DIR"], changed.OrderBy(n => n == "PATH" ? 0 : 1));
        // The shell's order first; an entry only the daemon had (WSL's GPU libs) is kept, after it.
        Assert.Equal($"/home/u/.local/bin{sep}/usr/bin{sep}/usr/lib/wsl/lib", env["PATH"]);
        Assert.Equal("/home/u/.nvm", env["NVM_DIR"]);
        Assert.Equal("C.UTF-8", env["LANG"]);
        Assert.Equal("dev", env["BEAGLETERM_INSTANCE"]);
        foreach (var name in new[] { "XDG_RUNTIME_DIR", "PS1", "SHLVL", "PWD", "_", "BASH_VERSION" })
            Assert.False(env.ContainsKey(name), name);
    }

    [Fact]
    public void ApplyTo_TwiceIsANoOp()
    {
        var sep = Path.PathSeparator;
        var env = new Dictionary<string, string?> { ["PATH"] = "/usr/bin" };
        var snapshot = new UserShellEnvironment.Snapshot(
            new Dictionary<string, string> { ["PATH"] = $"/opt/x{sep}/usr/bin" }, "/bin/bash", TimeSpan.Zero);

        UserShellEnvironment.ApplyTo(snapshot, n => env.GetValueOrDefault(n), (n, v) => env[n] = v);
        Assert.Empty(UserShellEnvironment.ApplyTo(snapshot, n => env.GetValueOrDefault(n), (n, v) => env[n] = v));
    }

    /// <summary>A daemon that replaces itself hands its PATH on, and rc files prepend to it without looking.</summary>
    [Fact]
    public void The_path_does_not_grow_with_every_replacement_of_the_daemon()
    {
        var sep = System.IO.Path.PathSeparator;
        var path = $"/usr/bin{sep}/bin";
        for (var update = 1; update <= 5; update++)
        {
            var shell = $"/home/u/shims{sep}/run/user/1000/fnm_multishells/{update}/bin{sep}/home/u/fnm{sep}{path}";
            path = UserShellEnvironment.MergePath(shell, path);
        }

        Assert.Equal(
            $"/home/u/shims{sep}/run/user/1000/fnm_multishells/5/bin{sep}/home/u/fnm{sep}/usr/bin{sep}/bin", path);
        Assert.Equal(path, UserShellEnvironment.MergePath($"/home/u/shims{sep}{path}", path));
    }

    [Fact]
    public void ParseReport_ReadsPastRcNoise_NulSeparated()
    {
        var stdout = "Welcome to Ubuntu\n__BEAGLE_SHELL_ENV__ is in this banner but not on its own line\n" +
            "\n__BEAGLE_SHELL_ENV__\n" +
            "PATH=/home/u/.local/bin:/usr/bin\0MULTI=line one\nline two\0BASH_FUNC_nvm%%=() { :; }\0=bad\0";

        var vars = UserShellEnvironment.ParseReport(stdout);

        Assert.NotNull(vars);
        Assert.Equal("/home/u/.local/bin:/usr/bin", vars["PATH"]);
        Assert.Equal("line one\nline two", vars["MULTI"]);       // NUL framing keeps a multi-line value whole
        Assert.False(vars.ContainsKey("BASH_FUNC_nvm%%"));        // an exported function is not a variable
        Assert.Equal(2, vars.Count);
    }

    [Fact]
    public void ParseReport_FallsBackToLines_WhenEnvHasNoNulOption()
    {
        var vars = UserShellEnvironment.ParseReport("\n__BEAGLE_SHELL_ENV__\nHOME=/home/u\nPATH=/usr/bin\n");
        Assert.Equal("/usr/bin", vars?["PATH"]);
        Assert.Equal("/home/u", vars?["HOME"]);
    }

    [Fact]
    public void ParseReport_WithoutAMarkerOrAPath_IsNoReport()
    {
        Assert.Null(UserShellEnvironment.ParseReport("PATH=/usr/bin\n"));               // the rc exited first
        Assert.Null(UserShellEnvironment.ParseReport("\n__BEAGLE_SHELL_ENV__\nHOME=/x\n")); // no PATH
    }

    // bash's `alias -p` quotes every value and writes a quote as '\''; dash and zsh's plain `alias`
    // leave off the keyword; a value can span lines; fish's `alias name 'value'` is not this shape.
    [Fact]
    public void ParseAliasDefinitions_ReadsWhatShellsPrint()
    {
        var aliases = UserShellEnvironment.ParseAliasDefinitions(
            "alias cdsp='claude --dangerously-skip-permissions'\n" +
            "alias say='echo '\\''hi there'\\'''\n" +
            "alias ..='cd ..'\n" +
            "alias sudo='sudo '\n" +
            "ll='ls -alF'\n" +
            "dq=\"printf \\\"%s\\\" \\$HOME\"\n" +
            "alias two='first\nsecond'\n" +
            "alias fishy 'not this'\n" +
            "alias bad/name='x'\n" +
            "alias unterminated='oops\n");

        Assert.Equal("claude --dangerously-skip-permissions", aliases["cdsp"]);
        Assert.Equal("echo 'hi there'", aliases["say"]);
        Assert.Equal("cd ..", aliases[".."]);
        Assert.Equal("sudo ", aliases["sudo"]);          // the trailing blank is bash's "expand the next word too"
        Assert.Equal("ls -alF", aliases["ll"]);
        Assert.Equal("printf \"%s\" $HOME", aliases["dq"]);
        Assert.Equal("first\nsecond", aliases["two"]);
        Assert.False(aliases.ContainsKey("fishy"));
        Assert.False(aliases.ContainsKey("bad/name"));
        Assert.False(aliases.ContainsKey("unterminated"));
        Assert.Equal(7, aliases.Count);
    }

    [Fact]
    public void ParseAliasReport_ReadsOnlyBetweenTheMarkers()
    {
        var stdout = "alias motd='printed by the rc'\n" +
            "\n__BEAGLE_SHELL_ALIASES__\nalias cdsp='claude --x'\n" +
            "\n__BEAGLE_SHELL_ENV__\nPATH=/usr/bin\0alias=notanalias\0";

        var aliases = UserShellEnvironment.ParseAliasReport(stdout);

        Assert.Equal("claude --x", Assert.Single(aliases).Value);
        Assert.Empty(UserShellEnvironment.ParseAliasReport("\n__BEAGLE_SHELL_ENV__\nPATH=/usr/bin\n"));
    }

    // The probe asks an interactive shell, so an alias ~/.bashrc defines is reported.
    [SkippableFact]
    public void RunProbe_ReportsTheAliasesTheRcFileDefines()
    {
        Skip.If(OperatingSystem.IsWindows(), "the probe runs a POSIX shell");
        Skip.IfNot(File.Exists("/bin/bash"), "needs bash");

        using var temp = TestTempDir.Create("shell-alias");
        var home = temp.Path;
        File.WriteAllText(Path.Combine(home, ".bashrc"), "alias cdsp='claude --dangerously-skip-permissions'\n");
        // A login shell reads ~/.bash_profile, which (as Ubuntu's ~/.profile does) sources ~/.bashrc.
        File.WriteAllText(Path.Combine(home, ".bash_profile"), ". \"$HOME/.bashrc\"\n");
        // bash with HOME pointed at the temp home, so the real ~/.bashrc is never read.
        var shell = Path.Combine(home, "bash-in-home.sh");
        File.WriteAllText(shell, $"#!/bin/sh\nHOME='{home}' exec /bin/bash \"$@\"\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = UserShellEnvironment.RunProbe(shell, TestTimeouts.Hang);

        Assert.NotNull(result.Variables);
        Assert.Equal("claude --dangerously-skip-permissions", result.Aliases?["cdsp"]);
    }

    [SkippableFact]
    public void RunProbe_ReadsARealShell_AndGivesUpOnOneThatNeverAnswers()
    {
        Skip.If(OperatingSystem.IsWindows(), "the probe runs a POSIX shell");

        using var temp = TestTempDir.Create("shell-probe");
        var dir = temp.Path;
        // A "shell" that ignores -ilc, prints rc-style noise to both streams, then reports.
        var chatty = Path.Combine(dir, "chatty.sh");
        File.WriteAllText(chatty,
            "#!/bin/sh\necho 'motd noise'\necho 'rc warning' >&2\n" +
            "printf '\\n%s\\n' __BEAGLE_SHELL_ENV__\nprintf 'PATH=/from/rc:/usr/bin\\0FOO=bar\\0'\n");
        var silent = Path.Combine(dir, "silent.sh");
        File.WriteAllText(silent, "#!/bin/sh\nsleep 30\n"); // a shell stopped on the tty never answers
        foreach (var f in new[] { chatty, silent })
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var ok = UserShellEnvironment.RunProbe(chatty, TestTimeouts.Hang);
        Assert.Equal("/from/rc:/usr/bin", ok.Variables?["PATH"]);
        Assert.Equal("bar", ok.Variables?["FOO"]);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stuck = UserShellEnvironment.RunProbe(silent, TimeSpan.FromSeconds(1));
        Assert.Null(stuck.Variables);
        Assert.Contains("did not answer", stuck.Failure);
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(1)); // gave up at its deadline, not before
    }

    [SkippableFact]
    public void RunProbe_AgainstTheRealUserShell_ReportsAPath()
    {
        Skip.If(OperatingSystem.IsWindows(), "the probe runs a POSIX shell");
        var result = UserShellEnvironment.RunProbe(UserShellEnvironment.ResolveShell(), TimeSpan.FromSeconds(30));
        Skip.If(result.Variables is null, $"this host's shell did not report: {result.Failure}");
        Assert.Contains("/bin", result.Variables!["PATH"]);
    }
}

/// <summary>
/// A default .psbashrc that is the GUI machine's own file applies only to hosts of the same kind.
/// The case: the Windows ~/.psbashrc, sent to a WSL distro that had none, defined
/// <c>cdsp='CLAUDE_CODE_…=1 claude …'</c>, and the distro ran it.
/// </summary>
public sealed class PsBashRcDefaultsHostTests
{
    [Fact]
    public void TheGuiMachinesOwnRc_IsNotAppliedOnADifferentPlatform()
    {
        var toLinux = PsBashRcDefaults.ForHost("alias x=y", "home", "windows", hostIsWindows: false);
        Assert.Null(toLinux.Content);
        Assert.Contains("not applied on a Linux host", toLinux.Skipped);

        var toWindows = PsBashRcDefaults.ForHost("alias x=y", "home", "linux", hostIsWindows: true);
        Assert.Null(toWindows.Content);
        Assert.NotNull(toWindows.Skipped);
    }

    [Fact]
    public void TheGuiMachinesOwnRc_IsAppliedOnTheSamePlatform()
    {
        Assert.Equal("alias x=y", PsBashRcDefaults.ForHost("alias x=y", "home", "windows", hostIsWindows: true).Content);
        Assert.Equal("alias x=y", PsBashRcDefaults.ForHost("alias x=y", "home", "macos", hostIsWindows: false).Content);
    }

    [Fact]
    public void AChosenFile_OrAnUnstatedOrigin_IsAppliedAnywhere()
    {
        // `path` is a file the user picked for hosts without their own; an older GUI says nothing.
        Assert.Equal("a", PsBashRcDefaults.ForHost("a", "path", "windows", hostIsWindows: false).Content);
        Assert.Equal("a", PsBashRcDefaults.ForHost("a", null, null, hostIsWindows: false).Content);
        Assert.Null(PsBashRcDefaults.ForHost("a", "path", "windows", hostIsWindows: false).Skipped);
    }

    [Fact]
    public void NoContent_IsNothingToSkip()
    {
        var none = PsBashRcDefaults.ForHost(null, "home", "windows", hostIsWindows: false);
        Assert.Null(none.Content);
        Assert.Null(none.Skipped);
    }
}
