using System.Diagnostics;
using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.ProcessNaming;

/// <summary>
/// The session server's processes carry a name of their own on Linux (<see cref="ProcessTitle"/>), read
/// from OUTSIDE the process the way a low-memory killer reads it: <c>/proc/&lt;pid&gt;/comm</c>. With the
/// executable's name, the framework-dependent daemon was <c>dotnet</c> — the name a build host's earlyoom
/// policy prefers to kill — and it was killed with the builds, taking every terminal with it.
///
/// <para>
/// Each test starts the real built binary with its own HOME, runtime and temp directories, so it
/// reaches no developer daemon, socket, database or log.
/// </para>
/// </summary>
public sealed class ProcessTitleTests
{
    private static readonly System.Text.StringBuilder Stderr = new();

    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");

    [Fact]
    public void TheNamesFitTheKernelsLimit()
    {
        // TASK_COMM_LEN is 16 with the NUL: a longer name is cut, and a policy matching the full
        // name would then never match.
        Assert.InRange(ProcessTitle.Daemon.Length, 1, ProcessTitle.MaxLength);
        Assert.InRange(ProcessTitle.Attach.Length, 1, ProcessTitle.MaxLength);
        Assert.NotEqual(ProcessTitle.Daemon, ProcessTitle.Attach);
    }

    [SkippableFact]
    public async Task TheAttachRelay_IsNamedBeagleAttach()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "comm is a Linux process attribute");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");

        using var dirs = new IsolatedDirs();
        var socketPath = Path.Combine(dirs.Runtime, "session-server.sock");
        await File.WriteAllTextAsync(socketPath + ".key", "test-key");

        // A daemon that accepts and never answers: the relay connects, sends auth and waits, alive.
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(1);

        using var relay = Start(dirs, "--attach");
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            using var accepted = await listener.AcceptAsync(cts.Token);

            // Connected: the relay is past its start, running on threads the runtime has named.
            Assert.Equal(ProcessTitle.Attach, ReadComm(relay.Id));
            // Only comm changes: a `pgrep -f` / `pkill -f` pattern on the command line still matches.
            Assert.Contains("BeagleTerm.SessionServer.dll --attach", ReadCmdline(relay.Id));
        }
        finally
        {
            await Stop(relay);
        }
    }

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task TheDaemon_IsNamedBeagleSessiond_AndStaysSo_AndLogsWhatASigtermMet()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "comm is a Linux process attribute");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");

        using var dirs = new IsolatedDirs();
        var socketPath = Path.Combine(dirs.Runtime, "session-server.sock");

        using var daemon = Start(dirs, "--daemon");
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            while (!File.Exists(socketPath))
            {
                if (daemon.HasExited) { daemon.WaitForExit(TestTimeouts.Hang); Assert.Fail($"the daemon exited ({daemon.ExitCode}) before binding its socket:\n{Stderr}"); }
                await Task.Delay(100, cts.Token);
            }
            Assert.Equal(ProcessTitle.Daemon, ReadComm(daemon.Id));

            // Still so once the runtime has started and named its own threads (thread pool, the
            // PowerShell prewarm): naming a thread never renames the process.
            await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
            Assert.Equal(ProcessTitle.Daemon, ReadComm(daemon.Id));
            Assert.Contains("BeagleTerm.SessionServer.dll --daemon", ReadCmdline(daemon.Id));

            // What an earlyoom kill sends. The daemon says so in its own log, with memory beside it.
            using (var kill = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("kill"), ["-TERM", daemon.Id.ToString()]) { WorkingDirectory = AppContext.BaseDirectory })!) await kill.WaitForExitAsync(cts.Token);
            await daemon.WaitForExitAsync(cts.Token);

            var log = await File.ReadAllTextAsync(dirs.ServerLog, cts.Token);
            Assert.Contains($"process name={ProcessTitle.Daemon}", log);
            Assert.Contains("oom_score_adj=", log);
            Assert.Contains("received SIGTERM (not a server.shutdown request)", log);
            Assert.Contains("MemAvailable=", log);
        }
        finally
        {
            await Stop(daemon);
        }
    }

    /// <summary>
    /// A stop signal is handled to the end: the teardown runs (it hangs the terminals up before their PTYs close, and
    /// removes the socket) and the server exits by itself. .NET used to end it as soon as the signal's handler returned.
    /// </summary>
    [SkippableTheory]
    [InlineData("--daemon", "session-server.sock", "-TERM")]
    [InlineData("--daemon", "session-server.sock", "-INT")]
    [InlineData("--local", "local-server.sock", "-TERM")]
    [InlineData("--local", "local-server.sock", "-INT")]
    [Trait("Category", "Integration")]
    public async Task AStopSignal_LetsTheTeardownFinish(string mode, string socket, string signal)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "signals are sent with kill");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");

        using var dirs = new IsolatedDirs();
        var socketPath = Path.Combine(dirs.Runtime, socket);
        using var server = Start(dirs, mode);
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            // The socket comes earlier: a signal between the two still ends the process at once.
            while (!Logged().Contains(StopSignals.ReadyLine))
            {
                Assert.False(server.HasExited, "the server exited before it handled signals");
                await Task.Delay(100, cts.Token);
            }
            Assert.True(File.Exists(socketPath), "a serving server has its socket");

            using (var kill = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("kill"), [signal, server.Id.ToString()]) { WorkingDirectory = AppContext.BaseDirectory })!) await kill.WaitForExitAsync(cts.Token);
            await server.WaitForExitAsync(cts.Token);

            Assert.Equal(0, server.ExitCode);
            Assert.False(File.Exists(socketPath), $"the socket was left behind:\n{Logged()}");
        }
        finally
        {
            await Stop(server);
        }

        string Logged()
        {
            try
            {
                using var reader = new StreamReader(new FileStream(dirs.ServerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                return reader.ReadToEnd();
            }
            catch (IOException) { return ""; } // not there yet
        }
    }

    /// <summary>
    /// A session server that cannot start says why and exits. It used to die of an unhandled exception, which on Linux is
    /// an abort: a core dump and a crash record for a folder name that is too long (two of them on a build machine,
    /// which nobody could explain), and nothing in its own log.
    /// </summary>
    [SkippableTheory]
    [InlineData("--daemon")]
    [InlineData("--local")]
    [Trait("Category", "Integration")]
    public async Task ASessionServerThatCannotStart_SaysWhy_AndExits_RatherThanAborting(string mode)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "an abort is a Linux process's end");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");

        using var dirs = new IsolatedDirs();
        lock (Stderr) Stderr.Clear(); // this run's own words only
        using var server = Start(dirs, mode, runtime: Path.Combine(dirs.Runtime, new string('r', 120)));
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            await server.WaitForExitAsync(cts.Token);
            string said;
            lock (Stderr) said = Stderr.ToString();
            Assert.Equal(5, server.ExitCode);
            Assert.Contains("The session server could not start: BeagleTerm.Utilities.SocketPathTooLongException", said);
            Assert.DoesNotContain("Unhandled exception", said);
            Assert.Contains("daemon start failed", await File.ReadAllTextAsync(dirs.ServerLog, cts.Token));
        }
        finally
        {
            await Stop(server);
        }
    }

    private static Process Start(IsolatedDirs dirs, string mode, string? runtime = null)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { ServerDll, mode },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var setting in BeagleTerm.Utilities.PathSettings.All)
            psi.Environment.Remove(setting.Variable);
        psi.Environment["HOME"] = dirs.Home;
        psi.Environment["TMPDIR"] = dirs.Temp;
        psi.Environment["BEAGLE_RUNTIME_DIR"] = runtime ?? dirs.Runtime;
        // The test host points every daemon's log at one shared file (TestServerLogIsolation); this one's is its own.
        psi.Environment["BEAGLE_SERVER_LOG"] = dirs.ServerLog;
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        psi.Environment[StopSignals.BoundEnvVar] = ((int)TestTimeouts.Hang.TotalMilliseconds).ToString(); // the whole teardown, on a busy machine too
        psi.Environment["BEAGLE_PTY_HOST"] = "off";
        psi.Environment.Remove("BEAGLETERM_INSTANCE");
        foreach (var xdg in new[] { "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(xdg);

        var p = Process.Start(psi)!;
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (Stderr) Stderr.AppendLine(line); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    private static async Task Stop(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        await p.WaitForExitAsync(cts.Token);
    }

    private static string ReadComm(int pid) => File.ReadAllText($"/proc/{pid}/comm").TrimEnd('\n');

    private static string ReadCmdline(int pid) => File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ');

    /// <summary>
    /// HOME and temp under the run's temp root; the runtime directory a second, short-named one beside
    /// them (0700, as the daemon requires of a socket directory), because the socket path counts against
    /// sun_path's 108 bytes and the daemon shortens a long socket name to its digest.
    /// </summary>
    private sealed class IsolatedDirs : IDisposable
    {
        private readonly DirectoryInfo _root = TestTemp.CreateSubdirectory("ptitle-");
        public string Home => Path.Combine(_root.FullName, "home");
        public string Temp => Path.Combine(_root.FullName, "tmp");
        public string ServerLog => Path.Combine(_root.FullName, "server.log");
        private readonly ShortSocketDir _runtime = ShortSocketDir.Create("rt"); // a runtime directory holds sockets: keep it short
        public string Runtime => _runtime.Path;

        public IsolatedDirs()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateDirectory(Temp);
        }

        public void Dispose()
        {
            _runtime.Dispose();
            try { _root.Delete(recursive: true); } catch { }
        }
    }
}
