using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Ctrl+Z in a terminal that has been through a live upgrade. Its job-control parent was the OLD daemon's
/// child, so init has it now; the stop was recognised only for a child of this daemon, so nothing said the
/// program was suspended and <c>process.resume</c> refused to continue it: the terminal was stuck for good.
///
/// Two daemons in one process cannot show that (the child's parent is the test host before and after), so
/// the terminal here is started through <c>setsid --fork</c>: the kernel has already handed its wrapper on.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeSuspendTests
{
    /// <summary>
    /// Suspends the way Claude Code does: reads raw, and on ^Z gives the terminal back, stops its own process
    /// group, and takes the terminal again when continued. 'q' ends it.
    /// </summary>
    private const string ClaudeLike = """
        echo $PPID > "$1"
        stty raw -echo
        printf 'ready\r\n'
        while k=$(dd bs=1 count=1 2>/dev/null | od -An -tx1 | tr -d ' \n'); [ -n "$k" ]; do
          case $k in
            1a) stty sane; printf 'has been suspended\r\n'; kill -TSTP 0; stty raw -echo; printf 'redrawn\r\n';;
            71) exit 7;;
            *) printf 'key-%s\r\n' "$k";;
          esac
        done
        """;

    /// <summary>
    /// Ctrl+C at the stopped program is held back from either: the user's window is told without an error, an agent is refused.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CtrlZ_AfterAnUpgrade_IsReported_AndResumeBringsTheProgramBack(bool usersWindow)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && JobControlParent.FindBash() is not null && File.Exists("/usr/bin/setsid"),
            "job control and live upgrade are Linux-only (and need bash and setsid)");
        if (!OperatingSystem.IsLinux()) return;

        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        var wrapper = 0;
        try
        {
            string smId;
            await using (var client = await DaemonWireClient.ConnectAsync(donor))
                smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;

            var (managed, pid) = await StartOrphanedTerminalAsync(smId);
            wrapper = pid;
            donor.ProcessHandlerForTests.SeedProcessForTest(managed);
            managed.AttachAndStartReading(null);

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            await using var terminal = await DaemonWireClient.ConnectAsync(successor);
            var processId = managed.Id;
            // What the app sends on every connection to a daemon, before anything is typed over it.
            if (usersWindow)
                LiveUpgradeTests.Result(await terminal.RequestAsync("desktop.subscribe", new { window = true }), "desktop.subscribe");
            LiveUpgradeTests.Result(await terminal.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 }), "process.attach");
            await LiveUpgradeTests.WaitForOutputAsync(terminal, processId, s => s.Contains("ready"), "the program's screen");

            // Twice: the second stop is the one a wrapper that resumed once must still honour.
            for (var round = 1; round <= 2; round++)
            {
                await TypeAsync(terminal, processId, "\x1a");
                await terminal.WaitForNotificationAsync("process.suspended");
                // What a user does at a frozen terminal. On resume it must not have ended the program.
                var interrupt = await InputAsync(terminal, processId, "\x03\x03");
                var told = usersWindow ? LiveUpgradeTests.Result(interrupt, "process.input") : interrupt.GetProperty("error").GetProperty("data");
                Assert.Equal("program-stopped", told.GetProperty("reason").GetString());
                if (usersWindow) Assert.False(told.GetProperty("written").GetBoolean());

                var resumed = LiveUpgradeTests.Result(await terminal.RequestAsync("process.resume", new { processId }), "process.resume");
                Assert.True(resumed.GetProperty("resumed").GetBoolean(), $"not resumed: {resumed}");
                Assert.False(resumed.GetProperty("suspended").GetBoolean());
                await terminal.WaitForNotificationAsync("process.resumed");
                var rounds = round;
                await LiveUpgradeTests.WaitForOutputAsync(terminal, processId, s => s.Split("redrawn").Length > rounds, "the redraw");
                // Raw again, and reading: a key arrives as itself, with no Enter.
                await TypeAsync(terminal, processId, "x");
                await LiveUpgradeTests.WaitForOutputAsync(terminal, processId, s => s.Split("key-78").Length > rounds, "a key after the resume");
            }

            await TypeAsync(terminal, processId, "q");
            await terminal.WaitForNotificationAsync("process.exited");
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
            if (wrapper > 0 && LiveUpgradeTests.IsAlive(wrapper)) UnixHandles.kill(-wrapper, UnixHandles.SigKill);
        }
    }

    private static async Task TypeAsync(DaemonWireClient client, string processId, string keys) =>
        LiveUpgradeTests.Result(await InputAsync(client, processId, keys), "process.input");

    private static Task<JsonElement> InputAsync(DaemonWireClient client, string processId, string keys) =>
        client.RequestAsync("process.input", new { processId, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)) });

    [SupportedOSPlatform("linux")]
    private static async Task<(ManagedProcess Process, int Wrapper)> StartOrphanedTerminalAsync(string smId)
    {
        var master = posix_openpt(ORdwr | ONoctty);
        Assert.True(master >= 0 && grantpt(master) == 0 && unlockpt(master) == 0, "no pseudoterminal");
        var name = new byte[128];
        Assert.Equal(0, ptsname_r(master, name, (nuint)name.Length));
        var tty = Encoding.ASCII.GetString(name, 0, Array.IndexOf(name, (byte)0));

        using var temp = TestTempDir.Create("orphan");
        var pidFile = temp.File("pid");
        var (bash, args) = JobControlParent.Wrap(JobControlParent.FindBash()!, "sh", ["-c", ClaudeLike, "sh", pidFile],
            new Dictionary<string, string>());
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false };
        foreach (var a in (string[])["-c", "t=$1; shift; exec setsid --fork --ctty \"$@\" <\"$t\" >\"$t\" 2>&1", "sh", tty, bash, .. args])
            start.ArgumentList.Add(a);
        using (var launcher = Process.Start(start)!) await launcher.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);

        int pid;
        var waited = Stopwatch.StartNew();
        while (!File.Exists(pidFile) || !int.TryParse(await File.ReadAllTextAsync(pidFile), out pid))
        {
            if (waited.Elapsed > TestTimeouts.Hang) throw new TimeoutException("the program never started");
            await Task.Delay(20);
        }
        var stat = await File.ReadAllTextAsync($"/proc/{pid}/stat");
        var parent = int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1]);
        Assert.NotEqual(Environment.ProcessId, parent); // the case under test

        var model = new ProcessModel
        {
            Id = "process:" + Guid.NewGuid().ToString("N"), SessionManagerId = smId, Pid = pid, Kind = ProcessKind.Pty,
            Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        };
        var connection = new AdoptedPtyConnection(master, UnixHandles.PidfdOpen(pid), pid);
        return (new ManagedProcess(model, connection, onExited: null) { UnderJobParent = true }, pid);
    }

    private const int ORdwr = 2, ONoctty = 0x100;
    [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ptsname_r(int fd, byte[] buffer, nuint length);
}
