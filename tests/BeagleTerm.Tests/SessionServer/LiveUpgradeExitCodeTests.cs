using System.Diagnostics;
using System.Runtime.Versioning;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// How a program ended, asked by a daemon that never was its parent: what every run under way at a live upgrade is to
/// the new daemon. Each of these reported -1 and "unknown", so a green run read as lost.
///
/// The programs here are started through a shell that has gone, or is about to go, so the test host is no parent of
/// theirs either and <c>waitpid</c> can tell it nothing. The states are in tests/Statewalk/models/checked/exit-after-upgrade.kdl;
/// <see cref="LiveUpgradeTwoProcessTests"/> does it with two daemons.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeExitCodeTests
{
    /// <summary>Kernels that have the call and must therefore pass the trial, so that a trial broken for good is no silent skip.</summary>
    [SkippableFact]
    public async Task TheTrial_SaysYes_OnAKernelThatHasTheCall()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && Environment.OSVersion.Version >= new Version(6, 15), "Linux before 6.15 tells only the parent");
        Assert.True(await ExitTrial.Answer.WaitAsync(TestTimeouts.Hang) == true);
        Assert.False(ExitTrial.SystemCannotTell);
    }

    [SkippableTheory]
    [InlineData("exit 0", 0)]
    [InlineData("exit 7", 7)]
    [InlineData("kill -KILL $$", 137)] // as a shell says it: 0 read as a green run
    public async Task AProgramThatEndsUnderTheNewDaemon_IsReportedWithItsOwnCode(string ending, int code)
    {
        Skip.IfNot(await ExitTrial.Answer.WaitAsync(TestTimeouts.Hang) == true, "this kernel tells only the parent how a process ended");
        if (!OperatingSystem.IsLinux()) return;
        using var program = await Orphan.StartAsync(ending, parentStays: false);
        var adopted = program.Adopt();
        program.LetEnd();
        await AssertEndedAsync(adopted, code, known: true);
    }

    /// <summary>Between the two: it has ended, and the old daemon, still there, has not collected it yet.</summary>
    [SkippableFact]
    public async Task AProgramThatEndedBeforeTheOldDaemonLeft_IsReportedOnceThatHasGone()
    {
        Skip.IfNot(await ExitTrial.Answer.WaitAsync(TestTimeouts.Hang) == true, "this kernel tells only the parent how a process ended");
        if (!OperatingSystem.IsLinux()) return;
        using var program = await Orphan.StartAsync("exit 7", parentStays: true);
        var pidfd = UnixHandles.PidfdOpen(program.Pid);
        program.LetEnd();
        await UntilAsync(() => program.State() == 'Z', "the program to end uncollected");
        var adopted = program.Adopt(pidfd);
        Assert.False(adopted.HasExited, "an end was reported before anyone could say how");
        program.ParentLeaves();
        await AssertEndedAsync(adopted, 7, known: true);
    }

    [SkippableFact]
    public async Task AProgramNobodyCanTellOf_IsUnknown_NotACodeOfItsOwn()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "live upgrade by descriptors is Linux-only");
        if (!OperatingSystem.IsLinux()) return;
        using var program = await Orphan.StartAsync("exit 7", parentStays: false);
        await AssertEndedAsync(program.Adopt(pidfd: -1), AdoptedPtyConnection.UnknownExitCode, known: false);
    }

    private static async Task AssertEndedAsync(AdoptedPtyConnection adopted, int code, bool known)
    {
        await UntilAsync(() => adopted.HasExited, "the end to be reported");
        Assert.Equal((code, known), (adopted.ExitCode, adopted.ExitCodeKnown));
        adopted.Release();
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        for (var waited = Stopwatch.StartNew(); !done(); await Task.Delay(10))
            if (waited.Elapsed > TestTimeouts.Hang) Assert.Fail($"timed out waiting for {what}");
    }

    /// <summary>A program that waits for <see cref="LetEnd"/>, started by a shell and not by the test host.</summary>
    [SupportedOSPlatform("linux")]
    private sealed class Orphan : IDisposable
    {
        private readonly TestTempDir _dir = TestTempDir.Create("ended");
        private Process _parent = null!;
        public int Pid { get; private set; }

        /// <remarks>The program also ends when its folder goes: <see cref="Dispose"/> can write and remove "go" between two looks.</remarks>
        /// <param name="parentStays">Its parent stays until <see cref="ParentLeaves"/> and never collects it. That parent is no shell:
        /// a shell collects every child that has ended, this program too, also after a command it runs itself (the echo). So it is
        /// waited for until it is <c>cat</c>, which only that can answer with the line it was sent.</param>
        public static async Task<Orphan> StartAsync(string ending, bool parentStays)
        {
            var o = new Orphan();
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
            var after = parentStays ? "exec cat" : "exit 0";
            foreach (var a in (string[])["-c", $"sh -c 'while [ -d \"${{1%/*}}\" ] && [ ! -e \"$1\" ]; do sleep 0.02; done; {ending}' sh \"$1\" >/dev/null </dev/null & echo $!; {after}", "sh", o.Go])
                start.ArgumentList.Add(a);
            o._parent = Process.Start(start)!;
            o.Pid = int.Parse((await o._parent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!);
            if (!parentStays)
            {
                await o._parent.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
                return o;
            }
            await o._parent.StandardInput.WriteLineAsync("there?");
            await o._parent.StandardInput.FlushAsync();
            Assert.Equal("there?", await o._parent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang));
            return o;
        }

        private string Go => _dir.File("go");

        public void LetEnd() => File.WriteAllText(Go, "");

        public void ParentLeaves() => _parent.StandardInput.Close();

        public AdoptedPtyConnection Adopt(int? pidfd = null)
        {
            // A real, unused terminal: only its end is asked about here.
            using var master = File.OpenHandle("/dev/ptmx", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return new AdoptedPtyConnection(UnixHandles.dup((int)master.DangerousGetHandle()), pidfd ?? UnixHandles.PidfdOpen(Pid), Pid);
        }

        /// <summary>The kernel's letter for it ('Z': ended, not collected), or null once it is gone.</summary>
        public char? State()
        {
            try { var stat = File.ReadAllText($"/proc/{Pid}/stat"); return stat[stat.LastIndexOf(')') + 2]; }
            catch (IOException) { return null; }
        }

        public void Dispose()
        {
            LetEnd();
            ParentLeaves();
            try { _parent.WaitForExit(TestTimeouts.Hang); } catch (InvalidOperationException) { }
            _parent.Dispose();
            _dir.Dispose();
        }
    }
}
