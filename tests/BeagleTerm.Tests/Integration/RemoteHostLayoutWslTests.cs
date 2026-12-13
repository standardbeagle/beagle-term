using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// The generated host scripts, RUN in a real WSL shell against a throwaway <c>$HOME</c> (and
/// <c>$XDG_RUNTIME_DIR</c>): a named instance's deploy replaces only its own directory, its
/// orphan-kill pattern selects only its own daemon, and its socket prologue names the socket the
/// daemon (<see cref="SocketPathBuilder"/>) would bind. Nothing here touches the user's real
/// <c>~/.beagle-term*</c> or any running daemon — the kill pattern is evaluated with <c>pgrep</c>,
/// never <c>pkill</c>, because a real pattern for the dev instance would match a real dev daemon.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RemoteHostLayoutWslTests
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;
    private readonly ITestOutputHelper _output;

    public RemoteHostLayoutWslTests(ITestOutputHelper output) => _output = output;

    private static string? Distro =>
        Environment.GetEnvironmentVariable("BEAGLE_E2E_WSL_DISTRO") is { Length: > 0 } d && d != "default" ? d : null;

    [SkippableFact]
    public async Task NamedInstanceDeploy_ReplacesOnlyItsOwnDirectory()
    {
        await SkipUnlessWslAsync();

        var winTemp = Directory.CreateTempSubdirectory("beagle-layout-wsl-").FullName;
        try
        {
            var tar = Path.Combine(winTemp, "payload.tar.gz");
            WritePayload(tar);

            string extract;
            using (RemoteHostLayout.UseForTest("dev"))
                extract = WslConnection.BuildPrepareScript("tok", tar, useFd: false, "hash-dev", 1, null) + "; " +
                          // The swap alone, with its pid-file kill aimed at a socket in the temp
                          // home: BuildSwapScript's prologue would aim it at the distro's real dev daemon.
                          "SOCK=\"$HOME/no.sock\"; " +
                          StagedDeploy.SwapScript(RemoteHostLayout.Current, "tok", useFd: false, tarWord: null);

            var output = await RunInTempHomeAsync(
                // The default instance's install, and a stale file in the dev one.
                "mkdir -p \"$HOME/.beagle-term\" \"$HOME/.beagle-term-dev\"; " +
                "echo keep > \"$HOME/.beagle-term/.version\"; echo stale > \"$HOME/.beagle-term-dev/stale\"; " +
                // The instance's own log survives its own redeploy (as SSH's always did).
                "echo log > \"$HOME/.beagle-term-dev/server.log\"; " +
                extract + "; " +
                "echo \"DEFAULT=$(cat \"$HOME/.beagle-term/.version\" 2>/dev/null || echo GONE)\"; " +
                "echo \"DEV=$(cat \"$HOME/.beagle-term-dev/.version\" 2>/dev/null || echo MISSING)\"; " +
                "echo \"STALE=$([ -e \"$HOME/.beagle-term-dev/stale\" ] && echo KEPT || echo REMOVED)\"; " +
                "echo \"BIN=$([ -x \"$HOME/.beagle-term-dev/workspace-server\" ] && echo OK || echo MISSING)\"; " +
                "echo \"LOG=$(cat \"$HOME/.beagle-term-dev/server.log\" 2>/dev/null || echo GONE)\"");

            Assert.Contains("LOG=log", output);
            Assert.Contains("DEFAULT=keep", output);
            Assert.Contains("DEV=hash-dev", output);
            Assert.Contains("STALE=REMOVED", output);
            Assert.Contains("BIN=OK", output);
        }
        finally
        {
            try { Directory.Delete(winTemp, recursive: true); } catch { /* best effort */ }
        }
    }

    [SkippableFact]
    public async Task OrphanKillPattern_SelectsOnlyItsOwnInstancesDaemon()
    {
        await SkipUnlessWslAsync();

        // pgrep in place of pkill: the same pattern, evaluated without killing anything. Only the
        // kill statements: the wait after them would sit out its cap on these live fakes.
        var select = string.Join("; ", RemoteHostLayout.For("dev").KillOrphanDaemonsScript
            .Split("; ")
            .Where(s => s.StartsWith("pkill -f ", StringComparison.Ordinal))
            .Select(s => s.Replace("pkill -f", "pgrep -f")));
        Assert.Equal(2, select.Split("pgrep -f").Length - 1);

        var output = await RunInTempHomeAsync(
            "for d in .beagle-term .beagle-term-dev .beagle-term-dev2; do " +
            "  mkdir -p \"$HOME/$d\"; printf '#!/bin/sh\\nsleep 30\\n' > \"$HOME/$d/workspace-server\"; " +
            "  chmod +x \"$HOME/$d/workspace-server\"; done; " +
            "\"$HOME/.beagle-term/workspace-server\" --daemon & P_DEFAULT=$!; " +
            "\"$HOME/.beagle-term-dev/workspace-server\" --daemon & P_DEV=$!; " +
            "\"$HOME/.beagle-term-dev2/workspace-server\" --daemon & P_DEV2=$!; " +
            "sleep 0.5; " +
            "SELECTED=\" $( { " + select + "; } | tr '\\n' ' ') \"; " +
            "case \"$SELECTED\" in *\" $P_DEV \"*) echo DEV=SELECTED ;; *) echo DEV=MISSED ;; esac; " +
            "case \"$SELECTED\" in *\" $P_DEFAULT \"*) echo DEFAULT=SELECTED ;; *) echo DEFAULT=SPARED ;; esac; " +
            "case \"$SELECTED\" in *\" $P_DEV2 \"*) echo DEV2=SELECTED ;; *) echo DEV2=SPARED ;; esac; " +
            "case \"$SELECTED\" in *\" $$ \"*) echo SELF=SELECTED ;; *) echo SELF=SPARED ;; esac; " +
            // The fakes' sleep children first, then the fakes: nothing outlives the test.
            "pkill -P $P_DEFAULT; pkill -P $P_DEV; pkill -P $P_DEV2; " +
            "kill $P_DEFAULT $P_DEV $P_DEV2 2>/dev/null; wait 2>/dev/null; true");

        Assert.Contains("DEV=SELECTED", output);
        Assert.Contains("DEFAULT=SPARED", output);
        Assert.Contains("DEV2=SPARED", output);
        Assert.Contains("SELF=SPARED", output);
    }

    // --- the kills wait for the daemon to EXIT, not for a fixed 0.3s ---------------------------
    //
    // A daemon's graceful shutdown deletes its socket path on the way out; one still exiting when
    // its successor binds unlinks the new socket. Each test's fake daemon takes 0.6s to exit on
    // SIGTERM (twice the fixed sleep the scripts used to end with) and marks the moment it does, so
    // a kill script that returns before then is caught. Every fake lives under a throwaway
    // instance's directory in a throwaway $HOME: the real kill patterns run, and cannot reach a
    // real daemon.

    /// <summary>A fake daemon at <c>$D/workspace-server</c> whose SIGTERM disposition is <paramref name="onTerm"/>.</summary>
    private static string FakeDaemon(string onTerm) =>
        "mkdir -p \"$D\"; " +
        $"printf '%s\\n' '#!/bin/sh' \"trap '{onTerm}' TERM\" 'while :; do sleep 0.05; done' > \"$D/workspace-server\"; " +
        "chmod +x \"$D/workspace-server\"; " +
        // Quoted path: the cmdline of THIS shell then never carries the daemon's path contiguously
        // with " --daemon", so the pattern under test cannot match the test itself.
        "\"$D/workspace-server\" --daemon & P=$!; sleep 0.3; ";

    private const string SlowExit = "sleep 0.6; touch $HOME/exited; exit 0";

    private static string ThrowawayInstance() => "layout-wait-" + Guid.NewGuid().ToString("N")[..8];

    private const string Timed =
        "_s=$(date +%s%N); ( {0} ); echo \"ELAPSED_MS=$(( ($(date +%s%N) - _s) / 1000000 ))\"; " +
        "[ -e \"$HOME/exited\" ] && echo WAITED || echo RETURNED_EARLY; " +
        "kill -9 $P 2>/dev/null; pkill -9 -P $P 2>/dev/null; wait 2>/dev/null; true";

    [SkippableFact]
    public async Task OrphanKill_ReturnsOnlyOnceTheDaemonHasExited()
    {
        await SkipUnlessWslAsync();
        var layout = RemoteHostLayout.For(ThrowawayInstance());

        var output = await RunInTempHomeAsync(
            $"D=\"$HOME/{layout.ServerDirName}\"; " + FakeDaemon(SlowExit) +
            string.Format(Timed, layout.KillOrphanDaemonsScript));

        Assert.Contains("WAITED", output);
    }

    [SkippableFact]
    public async Task PidFileKill_ReturnsOnlyOnceTheDaemonHasExited()
    {
        await SkipUnlessWslAsync();
        var layout = RemoteHostLayout.For(ThrowawayInstance());

        var output = await RunInTempHomeAsync(
            "export XDG_RUNTIME_DIR=\"$HOME/xdg\"; mkdir -p \"$XDG_RUNTIME_DIR\"; " + layout.SocketPathPrologue + "; mkdir -p \"$_BD\"; " +
            $"D=\"$HOME/{layout.ServerDirName}\"; " + FakeDaemon(SlowExit) +
            "echo $P > \"${SOCK%.sock}.pid\"; : > \"$SOCK\"; " +
            string.Format(Timed, layout.SocketPathPrologue + "; " + RemoteConnectionBase.KillDaemonByPidFileScript) +
            "; [ -e \"$SOCK\" ] || [ -e \"${SOCK%.sock}.pid\" ] && echo ENDPOINT=LEFT || echo ENDPOINT=REMOVED");

        Assert.Contains("WAITED", output);
        Assert.Contains("ENDPOINT=REMOVED", output);
    }

    [SkippableFact]
    public async Task PidFileKill_GivesUpOnADaemonThatIgnoresTerm()
    {
        await SkipUnlessWslAsync();
        var layout = RemoteHostLayout.For(ThrowawayInstance());

        // The wait is bounded: a daemon that never exits on SIGTERM costs the cap, never a hang.
        var output = await RunInTempHomeAsync(
            "export XDG_RUNTIME_DIR=\"$HOME/xdg\"; mkdir -p \"$XDG_RUNTIME_DIR\"; " + layout.SocketPathPrologue + "; mkdir -p \"$_BD\"; " +
            $"D=\"$HOME/{layout.ServerDirName}\"; " + FakeDaemon("") +
            "echo $P > \"${SOCK%.sock}.pid\"; " +
            string.Format(Timed, layout.SocketPathPrologue + "; " + RemoteConnectionBase.KillDaemonByPidFileScript) +
            "; echo SCRIPT=DONE");

        Assert.Contains("RETURNED_EARLY", output); // it never exited; the script returned anyway
        Assert.Contains("SCRIPT=DONE", output);
    }

    [SkippableFact]
    public async Task DaemonStart_ReportsTheBindAsItsLastLine_WhichIsWhatAWslStartTrusts()
    {
        // A WSL start no longer polls behind the start script when the script says RUNNING, so the
        // report itself is load-bearing: run the real script against a fake daemon that binds the
        // real socket path late, and read its output the way WslConnection does.
        await SkipUnlessWslAsync();
        var instance = ThrowawayInstance();
        var layout = RemoteHostLayout.For(instance);
        string start;
        using (RemoteHostLayout.UseForTest(instance))
            start = RemoteConnectionBase.DaemonStartScript($"~/{layout.ServerDirName}/workspace-server", "workspace-server", 10);

        var output = await RunInTempHomeAsync(
            "command -v python3 >/dev/null 2>&1 || { echo NOPY; exit 0; }; " +
            "export XDG_RUNTIME_DIR=\"$HOME/xdg\"; mkdir -p \"$XDG_RUNTIME_DIR\"; " + layout.SocketPathPrologue + "; mkdir -p \"$_BD\"; " +
            "echo \"$SOCK\" > \"$HOME/sockpath\"; " +
            $"D=\"$HOME/{layout.ServerDirName}\"; mkdir -p \"$D\"; " +
            // The fake: binds the socket 0.4s after launch (python3 as its child, so this sh with
            // the daemon's path in its cmdline stays alive for the start's liveness scan).
            "printf '%s\\n' '#!/bin/sh' 'echo $$ > \"$HOME/fakepid\"' 'sleep 0.4' " +
            "'python3 -c \"import socket,sys,time; s=socket.socket(socket.AF_UNIX); s.bind(sys.argv[1]); s.listen(1); time.sleep(15)\" \"$(cat \"$HOME/sockpath\")\"' " +
            "> \"$D/workspace-server\"; chmod +x \"$D/workspace-server\"; " +
            "_s=$(date +%s%N); echo 'REPORT<<'; ( " + layout.SocketPathPrologue + "; " + start + " ); echo '>>REPORT'; " +
            "echo \"ELAPSED_MS=$(( ($(date +%s%N) - _s) / 1000000 ))\"; " +
            // By the pid the fake recorded: this shell's own cmdline carries the start script, so a
            // pattern naming the daemon's path would match the test itself.
            "_DP=$(cat \"$HOME/fakepid\" 2>/dev/null); " +
            "[ -n \"$_DP\" ] && { pkill -P $_DP; kill $_DP; } 2>/dev/null; true");

        Skip.If(output.Contains("NOPY"), "no python3 in the distro to bind a Unix socket");
        var from = output.IndexOf("REPORT<<", StringComparison.Ordinal) + "REPORT<<".Length;
        var report = output[from..output.IndexOf(">>REPORT", StringComparison.Ordinal)];
        Assert.True(RemoteConnectionBase.DaemonStartReportedRunning(report), report);
    }

    [SkippableTheory]
    [InlineData("default", 0)]
    [InlineData("dev", 0)]
    [InlineData("a-rather-long-instance-n", 0)]
    // $HOME is /tmp/beagle-layout-XXXXXX (25 bytes), so XDG is 51: the 24-character instance's
    // natural path (108) and digest-named one (110) do not fit, its compacted suffix (94) does.
    [InlineData("a-rather-long-instance-n", 25)]
    public async Task SocketPrologue_NamesTheSocketTheDaemonBinds(string instance, int padding)
    {
        await SkipUnlessWslAsync();

        var prologue = RemoteHostLayout.For(instance).SocketPathPrologue;
        var output = await RunInTempHomeAsync(
            // Made: the prologue, like the daemon, uses XDG_RUNTIME_DIR only when it exists.
            $"XDG_RUNTIME_DIR=\"$HOME/{new string('x', Math.Max(1, padding))}\"; mkdir -p \"$XDG_RUNTIME_DIR\"; " +
            "echo \"XDG=$XDG_RUNTIME_DIR\"; " + prologue + "; echo \"SOCK=$SOCK\"");

        var xdg = Line(output, "XDG=");
        var expected = ExpectedSocket(xdg, instance);
        _output.WriteLine($"{instance}: {Line(output, "SOCK=")} (expected {expected}, {Encoding.UTF8.GetByteCount(expected)} bytes)");
        Assert.Equal(expected, Line(output, "SOCK="));
        Assert.True(Encoding.UTF8.GetByteCount(expected) <= SocketPathBuilder.MaxSocketPathBytes);
    }

    /// <summary><see cref="SocketPathBuilder.Build"/>'s rule, for a Linux XDG runtime dir.</summary>
    private static string ExpectedSocket(string xdg, string instance)
    {
        bool Fits(string p) => Encoding.UTF8.GetByteCount(p) <= SocketPathBuilder.MaxSocketPathBytes;
        var dir = $"{xdg}/beagle-term{SocketPathBuilder.InstanceSuffixFor(instance)}";
        var natural = $"{dir}/session-server.sock";
        if (Fits(natural)) return natural;
        var shortened = $"{dir}/{SocketPathBuilder.ShortSocketName("session-server")}.sock";
        if (Fits(shortened)) return shortened;
        return $"{xdg}/beagle-term{SocketPathBuilder.CompactInstanceSuffixFor(instance)}/{SocketPathBuilder.ShortSocketName("session-server")}.sock";
    }

    private static string Line(string output, string prefix) =>
        output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..]
        ?? throw new Xunit.Sdk.XunitException($"no '{prefix}' line in: {output}");

    private static void WritePayload(string path)
    {
        using var file = File.Create(path);
        using var gz = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, "BeagleTerm.SessionServer")
        {
            DataStream = new MemoryStream(Encoding.ASCII.GetBytes("#!/bin/sh\necho beagle-session-server test\n")),
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
        };
        tar.WriteEntry(entry);
    }

    /// <summary>
    /// Runs <paramref name="script"/> under <c>sh</c> with <c>HOME</c> pointed at a fresh temp
    /// directory (removed afterwards), so every <c>~</c> and <c>$HOME</c> in it is the throwaway one.
    /// </summary>
    private async Task<string> RunInTempHomeAsync(string script)
    {
        var wrapped =
            "_T=$(mktemp -d /tmp/beagle-layout-XXXXXX) || exit 97; export HOME=\"$_T\"; cd \"$HOME\"; " +
            "( " + script + " ); _rc=$?; rm -rf \"$_T\"; exit $_rc";
        var (code, stdout, stderr) = await RunWslAsync(wrapped);
        _output.WriteLine(stdout);
        if (stderr.Length > 0) _output.WriteLine("stderr: " + stderr);
        Assert.True(code == 0, $"exit {code}: {stdout}\n{stderr}");
        return stdout;
    }

    private static async Task SkipUnlessWslAsync()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drives wsl.exe; Windows only");
        var (code, stdout, _) = await RunWslAsync("echo READY");
        Skip.If(code != 0 || !stdout.Contains("READY"), "no WSL distro answered");
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunWslAsync(string script)
    {
        var psi = new ProcessStartInfo("wsl.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (Distro is { } distro) { psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(distro); }
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);

        using var process = Process.Start(psi)!;
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            return (process.ExitCode, (await stdout).Replace("\r", ""), (await stderr).Trim());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* gone */ }
            return (-1, string.Empty, "timed out");
        }
    }
}
