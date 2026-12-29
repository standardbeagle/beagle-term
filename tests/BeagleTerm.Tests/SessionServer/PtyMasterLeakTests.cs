using System.Collections.Concurrent;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every way a daemon PTY ends closes its master. Porta.Pty 1.0.7's Unix connection never closed its
/// controller fd, so each terminal that ended — exited and reaped, killed, disposed with its session
/// manager — left a <c>/dev/ptmx</c> open for the daemon's life (a two-day-old daemon held 22 for 6 live
/// terminals). Porta.Pty 2.x closes it on dispose (tomlm/Porta.Pty#8); these hold it to that through the
/// one spawn (<see cref="PortaPtySpawn"/>) and the dispose every path already makes, and — with
/// <see cref="PtyAsyncIo"/> — even while a read is parked and a background job keeps the slave open.
///
/// <para>
/// The proof is the process's own descriptor table: <c>/proc/self/fd/N</c> → <c>/dev/ptmx</c> with this
/// terminal's <c>tty-index</c>. A count of all masters would race the other suites spawning PTYs in
/// parallel; the (fd, tty-index) pair names this terminal's master and no other.
/// </para>
/// </summary>
public class PtyMasterLeakTests
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;

    [SkippableFact]
    public async Task Dispose_ClosesTheMaster_OfATerminalThatExited()
    {
        SkipUnlessProc();
        var pty = await Spawn("exit 0");
        var master = Master.Of(pty);
        Assert.True(master.IsOpen, "precondition: the spawn's master is open");

        Assert.True(await Task.Run(() => pty.WaitForExit((int)Budget.TotalMilliseconds)).WaitAsync(Budget));
        Assert.True(master.IsOpen, "an exit alone does not close it: the holder's dispose does");

        pty.Dispose();

        Assert.False(master.IsOpen, $"fd {master.Fd} (pts {master.TtyIndex}) is still open after Dispose");
    }

    [SkippableFact]
    public async Task Dispose_ClosesTheMaster_OfALiveTerminal_AndEndsIt()
    {
        SkipUnlessProc();
        var pty = await Spawn("exec sleep 60");
        var master = Master.Of(pty);

        pty.Dispose();

        Assert.False(master.IsOpen);
        Assert.True(await Task.Run(() => pty.WaitForExit((int)Budget.TotalMilliseconds)).WaitAsync(Budget),
            "the child outlived its terminal's dispose");
    }

    /// <summary>
    /// Porta.Pty ITSELF, with none of our spawn around it: its connection closes its own master on
    /// dispose, in both I/O modes. This is the claim the upgrade rests on (1.0.7 failed it, and this is the
    /// test that failed there), so it must not pass because a wrapper of ours closed the fd.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PortaPtyItself_ClosesItsMaster_OnDispose(bool useAsyncIo)
    {
        SkipUnlessProc();
        Skip.If(useAsyncIo && !PtyAsyncIo.Enabled, "UseAsyncIo needs pidfd_open (Linux 5.3+)");
        var pty = await PtyProvider.SpawnAsync(new PtyOptions
        {
            App = "/bin/sh",
            CommandLine = ["-c", "exec sleep 60"],
            Cols = 80,
            Rows = 24,
            Cwd = AppContext.BaseDirectory,
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["TERM"] = "xterm-256color" },
            UseAsyncIo = useAsyncIo,
        }, CancellationToken.None).WaitAsync(Budget);
        var master = Master.Of(pty);
        Assert.True(master.IsOpen, "precondition: the spawn's master is open");

        pty.Dispose();

        Assert.False(master.IsOpen, $"Porta.Pty left fd {master.Fd} (pts {master.TtyIndex}) open after Dispose (useAsyncIo={useAsyncIo})");
    }

    [SkippableFact]
    public async Task Dispose_ClosesTheMasterExactlyOnce_NeverANumberReusedSince()
    {
        SkipUnlessProc();
        // The freed number goes to the lowest-numbered open, so taking it ourselves nearly always works
        // at once; a parallel test can win it, so the scenario is repeated, and failing to arrange the
        // reuse at all is a failure, never a skip: the property is only proven when it is exercised.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var pty = await Spawn("exit 0");
            var master = Master.Of(pty);
            pty.Dispose();
            Assert.False(master.IsOpen);

            var taken = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
            try
            {
                var reused = false;
                for (var i = 0; i < 64 && !reused; i++)
                {
                    var h = File.OpenHandle("/dev/null");
                    taken.Add(h);
                    reused = (int)h.DangerousGetHandle() == master.Fd;
                }
                if (!reused) continue;

                pty.Dispose();

                Assert.Equal("/dev/null", File.ResolveLinkTarget($"/proc/self/fd/{master.Fd}", false)?.FullName);
                return;
            }
            finally
            {
                foreach (var h in taken) h.Dispose();
            }
        }
        Assert.Fail("could not take a disposed terminal's fd number in 10 attempts; the second Dispose was never exercised");
    }

    [SkippableFact]
    public async Task Dispose_WhileABackgroundJobHoldsTheSlave_StillReleasesTheMaster_AndEndsTheParkedRead()
    {
        SkipUnlessProc();
        Skip.IfNot(PtyAsyncIo.Enabled, "needs Porta.Pty's UseAsyncIo (pidfd_open, Linux 5.3+): the blocking read cannot be woken");
        // The shell leaves a job that ignores the hangup and keeps the slave open, then exits: the master
        // never reads EOF, so a blocking read would stay parked in the kernel holding the file and a thread.
        var pty = await Spawn("trap '' HUP; sleep 60 & echo \"job=$!\"; exit 0");
        var master = Master.Of(pty);
        var job = 0;
        try
        {
            job = await ReadJobPid(pty);
            Assert.True(await Task.Run(() => pty.WaitForExit((int)Budget.TotalMilliseconds)).WaitAsync(Budget));

            var parked = pty.ReaderStream.ReadAsync(new byte[256], 0, 256);
            await Task.Delay(100);
            Assert.False(parked.IsCompleted, "precondition: the read is parked (the job holds the slave, so no EOF)");

            pty.Dispose();

            Assert.False(master.IsOpen, $"fd {master.Fd} (pts {master.TtyIndex}) is still open after Dispose");
            var ended = await Task.WhenAny(parked, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(ended == parked, "the parked read outlived its terminal's dispose");
        }
        finally
        {
            if (job > 0) try { System.Diagnostics.Process.GetProcessById(job).Kill(); } catch { }
        }
    }

    [SkippableFact]
    public async Task TheSpawn_UsesTheNonBlockingController_WhereTheKernelCanWatchAnExit()
    {
        SkipUnlessProc();
        using var pty = await Spawn("exit 0");
        Assert.Equal(PtyAsyncIo.Enabled, pty.SupportsCancellableRead);
    }

    // ---- each way a process.* terminal ends, through the holder the daemon keeps ----

    [SkippableFact]
    public async Task Process_ThatExits_IsReaped_AndItsMasterClosed()
    {
        SkipUnlessProc();
        var (processes, managed, master) = await StartProcess("exit 0");

        await WaitUntil(() => managed.ExitReported);
        Assert.True(master.IsOpen, "kept for the reattach window until the reap");

        Assert.Equal(1, SessionManagerInstance.ReapExitedProcesses(processes, DateTime.UtcNow.AddMinutes(1)));

        Assert.Empty(processes);
        await WaitClosed(master);
    }

    [SkippableFact]
    public async Task Process_ThatIsKilled_IsReaped_AndItsMasterClosed()
    {
        SkipUnlessProc();
        // process.kill, tmux kill-pane and respawn-pane -k all end a process with TerminateAsync; this one
        // ignores the polite SIGHUP, so it is the hard kill that ends it.
        var (processes, managed, master) = await StartProcess("trap '' HUP; exec sleep 60");

        await managed.TerminateAsync().WaitAsync(Budget);
        await WaitUntil(() => managed.ExitReported);
        SessionManagerInstance.ReapExitedProcesses(processes, DateTime.UtcNow.AddMinutes(1));

        Assert.Empty(processes);
        await WaitClosed(master);
    }

    [SkippableFact]
    public async Task Process_DisposedWhileRunning_ClosesItsMaster()
    {
        SkipUnlessProc();
        // sm.stop / sm.disconnect, a desktop shutdown, the abandonment sweep and daemon shutdown all
        // dispose a live process with its session manager.
        var (_, managed, master) = await StartProcess("exec sleep 60");

        await Task.Run(managed.Dispose).WaitAsync(Budget);

        await WaitClosed(master);
    }

    // ---- the session.* id-space holds its PTYs the same way ----

    [SkippableFact]
    public async Task Session_ThatExits_IsReaped_AndItsMasterClosed()
    {
        SkipUnlessProc();
        var pty = await Spawn("exit 0");
        var master = Master.Of(pty);
        var session = new ManagedSession("s-leak", "t", "sh", AppContext.BaseDirectory, pty);
        var sessions = new ConcurrentDictionary<string, ManagedSession>();
        sessions["s-leak"] = session;
        session.StartReading();

        await WaitUntil(() => !session.IsRunning && session.ExitedAt is not null);
        Assert.Equal(1, SessionRpcHandler.ReapExitedSessions(sessions, DateTime.UtcNow.AddMinutes(1)));

        Assert.Empty(sessions);
        await WaitClosed(master);
    }

    [SkippableFact]
    public async Task Session_DisposedWhileRunning_ClosesItsMaster()
    {
        SkipUnlessProc();
        var pty = await Spawn("exec sleep 60");
        var master = Master.Of(pty);
        var session = new ManagedSession("s-live", "t", "sh", AppContext.BaseDirectory, pty);
        session.StartReading();

        await Task.Run(session.Dispose).WaitAsync(Budget);

        await WaitClosed(master);
    }

    // ---- helpers ----

    private static void SkipUnlessProc() =>
        Skip.IfNot(OperatingSystem.IsLinux() && Directory.Exists("/proc/self/fd"),
            "the master is read from /proc/self/fd; Porta.Pty's fd leak is a Unix one");

    private static Task<IPtyConnection> Spawn(string script) =>
        PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            App = "/bin/sh",
            CommandLine = ["-c", script],
            Cols = 80,
            Rows = 24,
            Cwd = AppContext.BaseDirectory,
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["TERM"] = "xterm-256color" },
        }, CancellationToken.None).WaitAsync(Budget);

    private static async Task<(ConcurrentDictionary<string, ManagedProcess>, ManagedProcess, Master)> StartProcess(string script)
    {
        var pty = await Spawn(script);
        var master = Master.Of(pty);
        var id = Guid.NewGuid().ToString("N");
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm-leak", Kind = ProcessKind.Pty, Command = "sh", Name = "sh",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24, Pid = pty.Pid,
        };
        var managed = new ManagedProcess(model, pty, onExited: null);
        var processes = new ConcurrentDictionary<string, ManagedProcess>();
        processes[id] = managed;
        managed.AttachAndStartReading(null);
        return (processes, managed, master);
    }

    /// <summary>
    /// The master closes when its holder is disposed — or, when a read was still in the kernel then,
    /// as that read returns (it returns EIO once the child is gone): promptly, but not always before
    /// Dispose itself has returned.
    /// </summary>
    private static async Task WaitClosed(Master master)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (master.IsOpen)
        {
            Assert.True(DateTime.UtcNow < deadline, $"fd {master.Fd} (pts {master.TtyIndex}) is still open after its holder was disposed");
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Budget;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not reached");
            await Task.Delay(20);
        }
    }

    private static async Task<int> ReadJobPid(IPtyConnection pty)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new byte[256];
        var deadline = DateTime.UtcNow + Budget;
        while (DateTime.UtcNow < deadline)
        {
            var n = await pty.ReaderStream.ReadAsync(buffer, 0, buffer.Length).WaitAsync(Budget);
            if (n <= 0) break;
            text.Append(System.Text.Encoding.ASCII.GetString(buffer, 0, n));
            var m = System.Text.RegularExpressions.Regex.Match(text.ToString(), @"job=(\d+)\r?\n");
            if (m.Success) return int.Parse(m.Groups[1].Value);
        }
        throw new TimeoutException($"no job pid in: {text}");
    }

    /// <summary>One terminal's master: its fd number and the pts index the kernel gave it.</summary>
    private readonly record struct Master(int Fd, int TtyIndex)
    {
        public static Master Of(IPtyConnection pty)
        {
            // Through Porta's own descriptor (the binding PtyWinsize resizes by): its streams need not be
            // FileStreams (UseAsyncIo's are not), and the number is read while a reference is held.
            var fd = -1;
            Assert.True(PortaDescriptor.Of(pty) is { } d && d.With(raw => { fd = raw; return true; }),
                "not a Porta.Pty Unix connection, or PortaDescriptor no longer binds to it");
            var index = TtyIndexOf(fd);
            Assert.True(index is not null, $"fd {fd} is not a /dev/ptmx master");
            return new Master(fd, index!.Value);
        }

        /// <summary>This fd still names this terminal's master (not merely a number reused since).</summary>
        public bool IsOpen => TtyIndexOf(Fd) == TtyIndex;

        private static int? TtyIndexOf(int fd)
        {
            try
            {
                if (File.ResolveLinkTarget($"/proc/self/fd/{fd}", false)?.FullName != "/dev/ptmx") return null;
                foreach (var line in File.ReadLines($"/proc/self/fdinfo/{fd}"))
                    if (line.StartsWith("tty-index:", StringComparison.Ordinal)
                        && int.TryParse(line["tty-index:".Length..].Trim(), out var index))
                        return index;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }
    }
}
