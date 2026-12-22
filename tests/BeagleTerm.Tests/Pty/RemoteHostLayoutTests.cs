using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The remote layout is per instance: the default instance keeps every historical path (so the
/// installed app upgrades onto the daemon it already runs), and a named instance — the dev backend,
/// E2E — gets its own install directory, socket directory, deploy lock and daemon, none of which a
/// script for another instance can touch.
///
/// <para>Uses <see cref="RemoteHostLayout.UseForTest"/> (an async-local override) rather than
/// <c>BEAGLETERM_INSTANCE</c>, which is process-wide and would race every parallel test.</para>
/// </summary>
public class RemoteHostLayoutTests
{
    // The historical layout, now the unconfigured branch: same directories, with the temp root
    // read from TMPDIR (default /tmp) as the daemon's Path.GetTempPath() does, and XDG_RUNTIME_DIR
    // ($_X) used only when its directory exists, as SocketPathBuilder does. Behaviour against a
    // real shell is pinned by RemoteHostLayoutShellTests.
    private const string HistoricPrologue =
        "_BD=\"${_X:+$_X/beagle-term}\"; " +
        "_BD=\"${_BD:-$_T/beagle-term-$(id -un)}\"; " +
        "SOCK=\"$_BD/session-server.sock\"";

    // ---- the default instance: exactly today's paths --------------------------------------

    [Fact]
    public void DefaultInstance_KeepsEveryHistoricalPath()
    {
        var layout = RemoteHostLayout.For(null);

        Assert.True(layout.IsDefault);
        Assert.Equal(".beagle-term", layout.ServerDirName);
        Assert.Equal("_LOCK=\"$HOME/.beagle-term.deploy.lock\"", layout.DeployLockPathScript);
        Assert.Contains(HistoricPrologue, layout.SocketPathPrologue, StringComparison.Ordinal);
        Assert.Same(layout, RemoteHostLayout.For("default"));
        Assert.Same(layout, RemoteHostLayout.For("  "));
    }

    [Fact]
    public void DefaultInstance_ScriptsBuiltThroughTheConnectionAreUnchanged()
    {
        using var _ = RemoteHostLayout.UseForTest("default");

        Assert.Contains(HistoricPrologue, RemoteConnectionBase.RemoteSocketPathPrologue, StringComparison.Ordinal);
        Assert.Equal(".beagle-term", RemoteConnectionBase.RemoteServerDirName);
        Assert.Contains("_D=\"$HOME/.beagle-term\"; _ST=\"$HOME/.beagle-term.staging-t\"",
            WslConnection.BuildPrepareScript("t", "C:/x.tar.gz", false, "h", 1, null));
        Assert.Contains("cat ~/.beagle-term/.version ", WslConnection.ProbeScript);
        Assert.Contains("cat ~/.beagle-term/.version-fd ", WorkspaceConnection.ProbeScript);
    }

    // ---- a named instance: its own everything ---------------------------------------------

    [Fact]
    public void NamedInstance_HasItsOwnInstallDirectoryLockAndSocketDirectory()
    {
        var layout = RemoteHostLayout.For("Dev");

        Assert.False(layout.IsDefault);
        Assert.Equal("dev", layout.Instance);
        Assert.Equal(".beagle-term-dev", layout.ServerDirName);
        Assert.Equal("_LOCK=\"$HOME/.beagle-term-dev.deploy.lock\"", layout.DeployLockPathScript);
        Assert.Contains("$_X/beagle-term-dev}", layout.SocketPathPrologue);
        Assert.Contains("$_T/beagle-term-$(id -un)-dev}", layout.SocketPathPrologue);
        Assert.Contains("_BD=\"$_RT/dev\"", layout.SocketPathPrologue);
        Assert.Equal("$HOME/.beagle-term-dev/daemon-start.log", layout.DaemonLogPath);
        // The daemon's own log is inside its own directory, not the default instance's.
        Assert.Equal("$HOME/.beagle-term-dev/server.log", layout.ServerLogPath);
        Assert.Equal("$HOME/.beagle-term/server.log", RemoteHostLayout.For(null).ServerLogPath);
    }

    [Fact]
    public void NamedInstance_IsNormalisedLikeEveryOtherPathComponent()
    {
        Assert.Equal(".beagle-term-etc", RemoteHostLayout.For("../../etc").ServerDirName);
        Assert.Equal(BeagleTermPaths.Normalize("My Work!"), RemoteHostLayout.For("My Work!").Instance);
    }

    [Fact]
    public void SocketPrologue_MirrorsTheDaemonsSunPathFallbacks()
    {
        // The daemon (SocketPathBuilder.Build) replaces the socket NAME with a digest when the path
        // would not fit sun_path, and compacts a named instance's suffix after that. The host
        // script must name the same file or it probes a socket nothing binds.
        var digest = SocketPathBuilder.ShortSocketName("session-server");
        var named = RemoteHostLayout.For("a-rather-long-instance-n");

        Assert.Contains($"[ ${{#SOCK}} -le {SocketPathBuilder.MaxSocketPathBytes} ] || SOCK=\"$_BD/{digest}.sock\"",
            RemoteHostLayout.For(null).SocketPathPrologue);
        Assert.Contains($"beagle-term{SocketPathBuilder.CompactInstanceSuffixFor("a-rather-long-instance-n")}}}",
            named.SocketPathPrologue);
        Assert.DoesNotContain("beagle-term-", RemoteHostLayout.For(null).SocketPathPrologue.Replace("$_T/beagle-term-$(id -un)", ""));
    }

    [Fact]
    public void NamedInstance_DeployScriptsOnlyEverTouchItsOwnDirectory()
    {
        using var _ = RemoteHostLayout.UseForTest("dev");

        var prepare = WslConnection.BuildPrepareScript("t", "C:/x.tar.gz", false, "h", 1, null);
        Assert.Contains("_D=\"$HOME/.beagle-term-dev\"; _ST=\"$HOME/.beagle-term-dev.staging-t\"", prepare);
        // Its sweep globs only its own leftovers: `.beagle-term-dev.` is no other instance's prefix.
        Assert.Contains("\"$HOME\"/.beagle-term-dev.staging-*", prepare);
        Assert.DoesNotContain("/.beagle-term.", prepare);
        Assert.DoesNotContain("/.beagle-term/", prepare);

        var swap = WslConnection.BuildSwapScript("t", false);
        Assert.Contains("$HOME/.beagle-term-dev.deploy.lock", swap);
        Assert.Contains("beagle-term-dev}", swap);
        Assert.Contains("_BK=\"$HOME/.beagle-term-dev.previous-t\"", swap);
    }

    [Fact]
    public void NamedInstance_ProbesReadItsOwnMarkersAndSocket()
    {
        using var _ = RemoteHostLayout.UseForTest("dev");

        foreach (var probe in new[] { WslConnection.ProbeScript, WorkspaceConnection.ProbeScript })
        {
            Assert.Contains("cat ~/.beagle-term-dev/.version ", probe);
            Assert.Contains("cat ~/.beagle-term-dev/.version-fd ", probe);
            Assert.Contains("beagle-term-dev}", probe);
            Assert.DoesNotContain("~/.beagle-term/", probe);
        }

        Assert.Contains("beagle-term-dev}", ConnectionDoctor.DaemonStatusScript);
        Assert.Contains("beagle-term-dev}", ConnectionDoctor.CleanSocketScript);
        Assert.Contains("beagle-term-dev}", RemoteConnectionBase.SocketLivenessScriptForTest);
        Assert.Contains(".beagle-term-dev/BeagleTerm.SessionServer.dll", WslConnection.BuildSocketPollScript(useFdInvocation: true));
    }

    [Fact]
    public void DaemonAndRelay_AreToldTheirInstance()
    {
        using var _ = RemoteHostLayout.UseForTest("dev");

        var start = RemoteConnectionBase.DaemonStartScript(
            "'/usr/bin/dotnet' ~/.beagle-term-dev/BeagleTerm.SessionServer.dll", "BeagleTerm.SessionServer.dll", 10);
        // Both launch branches: setsid, and the nohup fallback (where an assignment prefix would
        // have been taken for the command name).
        Assert.Contains("then setsid env BEAGLETERM_INSTANCE=dev MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 $_GENV '/usr/bin/dotnet' ~/.beagle-term-dev/BeagleTerm.SessionServer.dll --daemon", start);
        Assert.Contains("nohup env BEAGLETERM_INSTANCE=dev MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 $_GENV '/usr/bin/dotnet'", start);
        Assert.Contains("_EXP=\"$(cd ~ && pwd)/.beagle-term-dev/BeagleTerm.SessionServer.dll\"", start);

        Assert.Equal(
            "cd /; exec env BEAGLETERM_INSTANCE=dev MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 '/usr/bin/dotnet' ~/.beagle-term-dev/BeagleTerm.SessionServer.dll --attach",
            WslConnection.BuildAttachCommand(useFdInvocation: true, "/usr/bin/dotnet"));
        Assert.Equal(
            "cd /; exec env BEAGLETERM_INSTANCE=dev MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 ~/.beagle-term-dev/workspace-server --attach",
            WslConnection.BuildAttachCommand(useFdInvocation: false, null));
    }

    [Fact]
    public void DefaultInstance_IsPinnedToo_SoAHostProfileCannotMoveItsDaemon()
    {
        using var _ = RemoteHostLayout.UseForTest(null);
        Assert.StartsWith("cd /; exec env BEAGLETERM_INSTANCE=default MALLOC_ARENA_MAX=2 DOTNET_EnableDiagnostics_Debugger=0 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 ~/.beagle-term/workspace-server",
            WslConnection.BuildAttachCommand(useFdInvocation: false, null));
    }

    /// <summary>
    /// Every kill of a remote daemon or relay left its <c>clr-debug-pipe-*</c> FIFOs in the host's
    /// temp directory. The launch turns the managed debugger transport off on both launch branches
    /// and the relay, for every instance — and ONLY that knob: the diagnostics IPC socket is what
    /// <c>dotnet-dump</c>/<c>dotnet-stack</c> attach to, and a blanket <c>EnableDiagnostics=0</c>
    /// would take it too.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("dev")]
    public void DaemonAndRelay_DisableOnlyTheManagedDebuggerTransport(string? instance)
    {
        using var _ = RemoteHostLayout.UseForTest(instance);

        var start = RemoteConnectionBase.DaemonStartScript("~/.beagle-term/workspace-server", "workspace-server", 10);
        var relays = new[]
        {
            WslConnection.BuildAttachCommand(useFdInvocation: false, null),
            WslConnection.BuildAttachCommand(useFdInvocation: true, "/usr/bin/dotnet"),
        };

        Assert.Contains("setsid env BEAGLETERM_INSTANCE=", start);
        foreach (var script in relays.Append(start))
        {
            Assert.Contains($" {DaemonLaunchEnvironment.DisableDebugger} ", script);
            Assert.DoesNotContain("DOTNET_EnableDiagnostics=", script);
            Assert.DoesNotContain("DOTNET_EnableDiagnostics_IPC", script);
        }
        // Both daemon branches carry it (setsid and the nohup fallback).
        Assert.Equal(2, CountOf(start, DaemonLaunchEnvironment.DisableDebugger));
    }

    /// <summary>
    /// Every remote daemon and relay starts in <c>/</c>, never in the <c>~</c> an SSH exec channel or a WSL shell lands
    /// in: a tool that claims same-named processes (<c>dotnet</c>) by working directory found the daemon under
    /// <c>~</c> and stopped it, with every terminal it held. Both daemon branches launch between the <c>cd /</c> and
    /// the <c>cd</c> back; the relays (WSL and SSH <c>--attach</c>) begin with it.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("dev")]
    public void DaemonAndRelays_StartInTheNeutralDirectory(string? instance)
    {
        using var _ = RemoteHostLayout.UseForTest(instance);
        Assert.Equal("/", RemoteHostLayout.NeutralDirectory);

        var start = RemoteConnectionBase.DaemonStartScript("~/.beagle-term/workspace-server", "workspace-server", 10);
        var enter = start.IndexOf("_LWD=$(pwd); cd / 2>/dev/null || :; ", StringComparison.Ordinal);
        var leave = start.IndexOf("cd \"$_LWD\" 2>/dev/null || :; ", StringComparison.Ordinal);
        var setsid = start.IndexOf("setsid env BEAGLETERM_INSTANCE=", StringComparison.Ordinal);
        var nohup = start.IndexOf("nohup env BEAGLETERM_INSTANCE=", StringComparison.Ordinal);
        Assert.True(enter >= 0 && leave > enter, start);
        Assert.InRange(setsid, enter, leave);
        Assert.InRange(nohup, enter, leave);
        // Nothing else in the script launches the daemon outside that window.
        Assert.Equal(2, CountOf(start, " --daemon </dev/null"));

        foreach (var relay in new[]
                 {
                     WslConnection.BuildAttachCommand(useFdInvocation: false, null),
                     WslConnection.BuildAttachCommand(useFdInvocation: true, "/usr/bin/dotnet"),
                     WorkspaceConnection.BuildAttachCommand("~/.beagle-term/workspace-server"),
                 })
        {
            Assert.StartsWith("cd /; exec env BEAGLETERM_INSTANCE=", relay);
            Assert.EndsWith(" --attach", relay);
        }
    }

    private static int CountOf(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>
    /// glibc's per-thread malloc arenas were 25-56 MB of a measured daemon's private memory. The
    /// cap rides the same <c>env</c> prefix as the instance, so the daemon AND the SSH relay get
    /// it on both launch branches, for every instance.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("dev")]
    public void DaemonAndRelay_CapMallocArenas(string? instance)
    {
        using var _ = RemoteHostLayout.UseForTest(instance);

        var start = RemoteConnectionBase.DaemonStartScript(
            "~/.beagle-term/workspace-server", "workspace-server", 10);
        Assert.Contains($"setsid env BEAGLETERM_INSTANCE={instance ?? "default"} MALLOC_ARENA_MAX=2 ", start);
        Assert.Contains($"nohup env BEAGLETERM_INSTANCE={instance ?? "default"} MALLOC_ARENA_MAX=2 ", start);
        Assert.Contains(" MALLOC_ARENA_MAX=2 ", WslConnection.BuildAttachCommand(useFdInvocation: false, null));
        Assert.Contains(" MALLOC_ARENA_MAX=2 ", WslConnection.BuildAttachCommand(useFdInvocation: true, "/usr/bin/dotnet"));
    }

    // ---- kill patterns: one instance never reaches another's daemon ------------------------

    public static TheoryData<string, string, bool> KillPatternCases => new()
    {
        // (instance whose script runs, daemon cmdline, should match)
        { "default", "/home/u/.beagle-term/workspace-server --daemon", true },
        { "default", "/usr/bin/dotnet /home/u/.beagle-term/BeagleTerm.SessionServer.dll --daemon", true },
        { "default", "/home/u/.beagle-term-dev/workspace-server --daemon", false },
        { "default", "/usr/bin/dotnet /home/u/.beagle-term-dev/BeagleTerm.SessionServer.dll --daemon", false },
        { "dev", "/home/u/.beagle-term-dev/workspace-server --daemon", true },
        { "dev", "/usr/bin/dotnet /home/u/.beagle-term-dev/BeagleTerm.SessionServer.dll --daemon", true },
        { "dev", "/home/u/.beagle-term/workspace-server --daemon", false },
        { "dev", "/home/u/.beagle-term-dev2/workspace-server --daemon", false },
        { "dev", "/home/u/.beagle-term-dev/workspace-server --attach", false },
        { "e2e", "/usr/bin/dotnet /home/u/.beagle-term-dev/BeagleTerm.SessionServer.dll --daemon", false },
    };

    [Theory]
    [MemberData(nameof(KillPatternCases))]
    public void KillOrphans_MatchesOnlyItsOwnInstancesDaemons(string instance, string cmdline, bool expected)
    {
        var patterns = PkillPatterns(RemoteHostLayout.For(instance).KillOrphanDaemonsScript);
        Assert.Equal(2, patterns.Count);
        Assert.Equal(expected, patterns.Any(p => Regex.IsMatch(cmdline, p)));
    }

    [Theory]
    [InlineData("default")]
    [InlineData("dev")]
    [InlineData("my.inst")]
    public void KillOrphans_CannotMatchTheShellRunningIt(string instance)
    {
        // pkill -f matches the whole cmdline, and `sh -c "<script>"` carries the script there. The
        // bracket form must not match its own text, or the deploy kills itself mid-way.
        var script = RemoteHostLayout.For(instance).KillOrphanDaemonsScript;
        var shellCmdline = "sh -c " + script;
        foreach (var pattern in PkillPatterns(script))
            Assert.False(Regex.IsMatch(shellCmdline, pattern), $"'{pattern}' matches its own shell");
    }

    [Fact]
    public void KillOrphans_ThroughTheWslConnection_IsTheCurrentInstances()
    {
        using var _ = RemoteHostLayout.UseForTest("dev");
        Assert.Contains("'[.]beagle-term-dev/workspace-server --daemon'", WslConnection.KillOrphanDaemonsScript);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("dev")]
    [InlineData("my.inst")]
    public void KillOrphans_WaitsOnExactlyThePatternsItKilled_AndIsBounded(string instance)
    {
        // The wait after the kill is pgrep over the SAME bracket patterns: a different pattern could
        // wait on another instance's daemon (or this shell), and none at all was a fixed sleep.
        var script = RemoteHostLayout.For(instance).KillOrphanDaemonsScript;
        var waited = Regex.Matches(script, "pgrep -f '([^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(PkillPatterns(script), waited);
        Assert.Contains("while [ $_w -lt 40 ]", script);
        Assert.DoesNotContain("sleep 0.3", script);
        Assert.EndsWith("exit 0", script);
    }

    [Fact]
    public void PidFileKill_WaitsForThePidItSignalled_AndOnlyWhenThereWasOne()
    {
        var script = RemoteConnectionBase.KillDaemonByPidFileScript;
        Assert.Contains("if [ -n \"$_PID\" ]; then " + RemoteConnectionBase.AwaitPidExitScript + "; fi", script);
        Assert.Contains("kill -0 \"$_PID\"", RemoteConnectionBase.AwaitPidExitScript);
        // A zombie has exited; waiting on one would cost the full cap where pid 1 does not reap.
        Assert.Contains("State:[[:space:]]*Z", RemoteConnectionBase.AwaitPidExitScript);
        Assert.Contains("while [ $_w -lt 40 ]", RemoteConnectionBase.AwaitPidExitScript);
        Assert.DoesNotContain("sleep 0.3", script);
    }

    private static List<string> PkillPatterns(string script) =>
        Regex.Matches(script, "pkill -f '([^']+)'").Select(m => m.Groups[1].Value).ToList();
}
