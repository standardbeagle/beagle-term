using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Closing a terminal whose interactive bash runs a loop, with the hangup made to arrive at a chosen instant inside bash:
/// a preloaded library holds bash right before one libc call until the hangup is there (kept pending meanwhile, so it is
/// seen wherever the close stops the shell), then hands it to bash's handler and lets it make the call.
/// No load and no repetition: each order happens every time.
/// </summary>
public sealed class TerminalSessionLinuxTests : IDisposable
{
    private const string Hold = """
        #define _GNU_SOURCE
        #include <dlfcn.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <signal.h>
        #include <stdlib.h>
        #include <string.h>
        #include <time.h>
        #include <unistd.h>
        #include <sys/types.h>
        #include <sched.h>
        static int done;
        static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec / 1e9; }
        static void at(const char *call) {
            const char *want = getenv("HOLD_AT"), *arm = getenv("HOLD_ARM"), *held = getenv("HOLD_HELD");
            if (done || !want || !arm || !held || strcmp(want, call) || getpid() != getpgrp() || getpid() == getsid(0) == !!getenv("HOLD_JOB") || access(arm, F_OK)) return;
            done = 1;
            int yield = !!getenv("HOLD_YIELD");        /* wait in user space, as a process preempted between two sleeps is */
            /* The hangup is kept pending while held, and handed to bash's own handler here, at the chosen instant. Left
               unblocked, one delivered between two sleeps (the close stops the shell wherever it is) interrupted no sleep and
               was pending no more, so the hold missed it and kept bash for its whole bound. */
            sigset_t hup, was; sigemptyset(&hup); sigaddset(&hup, SIGHUP);
            sigprocmask(SIG_BLOCK, &hup, &was);
            close(open(held, O_CREAT | O_WRONLY, 0600));
            for (double until = now() + 20; now() < until;) {
                sigset_t p; struct timespec t = { 0, 5000000 };
                if (!sigpending(&p) && sigismember(&p, SIGHUP)) break;
                if (yield) sched_yield(); else nanosleep(&t, 0);
            }
            sigprocmask(SIG_SETMASK, &was, 0);
        }
        #define NEXT(ret, name, ...) static ret (*next)(__VA_ARGS__); if (!next) next = (ret (*)(__VA_ARGS__))dlsym(RTLD_NEXT, name)
        pid_t waitpid(pid_t p, int *s, int o) { NEXT(pid_t, "waitpid", pid_t, int *, int); if (!(o & 1)) at("waitpid"); return next(p, s, o); }
        pid_t fork(void) { NEXT(pid_t, "fork", void); at("fork"); pid_t p = next(); if (p > 0) at("forked"); return p; }
        int setpgid(pid_t a, pid_t b) { NEXT(int, "setpgid", pid_t, pid_t); at("setpgid"); return next(a, b); }
        """;

    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Arms the hold from inside bash's loop, right before the program it is to be held at: a builtin with a redirection,
    /// so bash forks, waits and sets no group for it. The test used to arm it itself once it saw the loop run, which had to
    /// land inside the <c>sleep 1</c> before the <c>sleep 600</c>: a test thread held up for that second (two test hosts
    /// side by side) armed it with bash already waiting out the <c>sleep 600</c>, and the test timed out waiting for the hold.
    /// </summary>
    private const string ArmHold = ": >arm";
    private readonly TestTempDir _temp = TestTempDir.Create("close");
    private string _dir => _temp.Path;
    private readonly string _terminal = Guid.NewGuid().ToString("N");

    private string At(string name) => Path.Combine(_dir, name);

    private async Task<IPtyConnection> BashAsync(string line, bool asJob, string? holdAt = null, bool holdInUserSpace = false)
    {
        var env = new Dictionary<string, string> { [SessionManagerInstance.ProcessIdEnvVar] = _terminal };
        if (holdAt is not null)
        {
            (env["LD_PRELOAD"], env["HOLD_AT"], env["HOLD_ARM"], env["HOLD_HELD"]) = (BuildHold(), holdAt, At("arm"), At("held"));
        }
        if (asJob) env["HOLD_JOB"] = "1";
        if (holdInUserSpace) env["HOLD_YIELD"] = "1";
        string[] bash = ["--norc", "--noprofile", "-i"];
        var (app, args) = asJob ? JobControlParent.Wrap("/bin/bash", "/bin/bash", bash, env) : ("/bin/bash", bash);
        var pty = await PtyProvider.SpawnAsync(new PtyOptions
        {
            Name = "close", Cols = 80, Rows = 24, Cwd = _dir,
            App = app, CommandLine = args, Environment = env,
        }, CancellationToken.None);
        _ = Task.Run(async () => { var b = new byte[4096]; try { while (await pty.ReaderStream.ReadAsync(b) > 0) { } } catch { } });
        pty.WriterStream.Write(System.Text.Encoding.UTF8.GetBytes(line + "\n"));
        pty.WriterStream.Flush();
        return pty;
    }

    private string BuildHold()
    {
        File.WriteAllText(At("hold.c"), Hold);
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("gcc")) { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-shared", "-fPIC", "-w", "-o", At("hold.so"), At("hold.c"), "-ldl" }, RedirectStandardError = true };
        using var gcc = Process.Start(psi)!;
        Assert.True(gcc.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds) && gcc.ExitCode == 0, "the hold library did not build");
        return At("hold.so");
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>Everything started in this test's terminal, whatever session or parent it has now.</summary>
    private List<int> Running() => [.. Directory.EnumerateDirectories("/proc").Select(d => int.TryParse(Path.GetFileName(d), out var p) ? p : 0)
        .Where(p => p > 0 && ProcSessionTable.Instance.Read(p) is { Gone: false } && ProcSessionTable.Instance.Marker(p) == _terminal)];

    /// <summary>Closes the terminal; when the polite close runs out, what was still there is recorded for the failure message.</summary>
    private (PtyTermination.Outcome Outcome, string Why) Close(IPtyConnection pty, TimeSpan softGrace)
    {
        _leaderPid = pty.Pid;
        var started = Environment.TickCount64;
        string? why = null;
        var outcome = PtyTermination.Terminate(pty, softGrace, Grace,
            softGraceExpired: () => why = Snapshot($"polite close ran out after {Environment.TickCount64 - started} ms; exit seen: {pty.WaitForExit(0)}"));
        return (outcome, why ?? "");
    }

    private int Job(string name) => int.Parse(File.ReadAllText(At(name)).Trim());

    [SkippableTheory]
    [InlineData("waitpid", false)] // bash notes the hangup and then waits for the program
    [InlineData("fork", false)]    // ...and then starts one
    [InlineData("forked", false)]  // it has just started one, which nothing knows of yet
    [InlineData("setpgid", false)]
    [InlineData("waitpid", true)]  // the same with bash as the job of a job-control parent, as in most terminals
    [InlineData("fork", true)]
    [InlineData("forked", true)]
    [InlineData("setpgid", true)]
    // Stopped by the close between two of the hold's sleeps (the gate's two failures, 2026-12-21): the hangup is handled
    // outside a sleep, so it neither interrupts one nor stays pending. The hold must still let bash go at once.
    [InlineData("forked", false, true)]
    [InlineData("fork", true, true)]
    public async Task ClosingATerminal_WhereverBashIsInItsLoop_EndsBashAndWhatTheLoopStarted(string call, bool asJob, bool heldInUserSpace = false)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/gcc"), "needs Linux and gcc");
        using var pty = await BashAsync($"while :; do sleep 1; {ArmHold}; sleep 600; done", asJob, call, heldInUserSpace);
        await UntilAsync(() => File.Exists(At("held")), $"bash at {call}");

        var (outcome, why) = Close(pty, Grace);

        Assert.True(outcome == PtyTermination.Outcome.Exited, $"{outcome}\n{why}");
        await UntilAsync(() => Running().Count == 0, "everything the loop started to end");
    }

    [SkippableFact]
    public async Task ClosingATerminal_WhoseShellWaitsForItsLoopsProgram_EndsBoth()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "needs Linux");
        using var pty = await BashAsync("while :; do touch started; sleep 600; done", asJob: true);
        await UntilAsync(() => File.Exists(At("started")) && Running().Count == 3, "the loop");

        var (outcome, why) = Close(pty, Grace);
        Assert.True(outcome == PtyTermination.Outcome.Exited, $"{outcome}\n{why}");

        await UntilAsync(() => Running().Count == 0, "bash and its program to end");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingATerminal_LeavesWhatTheUserDetached(bool asJob)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/gcc") && File.Exists("/usr/bin/setsid"), "needs Linux, gcc and setsid");
        using var pty = await BashAsync(
            "setsid sh -c 'echo $$ >setsid; exec sleep 601' & nohup sleep 602 >/dev/null 2>&1 & echo $! >nohup; sleep 603 & echo $! >disown; disown; " +
            $"sleep 604 & echo $! >job; touch ready; while :; do sleep 1; {ArmHold}; sleep 600; done", asJob, "fork");
        await UntilAsync(() => File.Exists(At("ready")) && File.Exists(At("setsid")), "the jobs");
        await UntilAsync(() => File.Exists(At("held")), "bash about to start the loop's next program");

        var (outcome, why) = Close(pty, Grace);
        Assert.True(outcome == PtyTermination.Outcome.Exited, $"{outcome}\n{why}");

        int[] detached = [Job("setsid"), Job("nohup"), Job("disown")];
        await UntilAsync(() => Running().Count <= detached.Length, "the loop's program and the plain job to end");
        Assert.Equal(detached.Order(), Running().Order());
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AShellThatIgnoresTheHangup_IsKilledWithItsProgram_AndNotWhatLeftItsSession(bool asJob)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid"), "needs Linux and setsid");
        using var pty = await BashAsync("trap '' HUP; setsid sh -c 'echo $$ >setsid; exec sleep 601' & touch ready; while :; do sleep 600; done", asJob);
        await UntilAsync(() => File.Exists(At("ready")) && File.Exists(At("setsid")) && Running().Count == (asJob ? 4 : 3), "the loop");

        var (outcome, why) = Close(pty, TimeSpan.FromMilliseconds(400));

        Assert.Equal(PtyTermination.Outcome.Forced, outcome);
        // The forced path records what was still there, the leader first.
        Assert.Contains("polite close ran out", why);
        Assert.Contains("LEADER " + pty.Pid + " (", why);
        await UntilAsync(() => Running().Count <= 1, "bash and its program to end");
        Assert.Equal([Job("setsid")], Running());
    }


    /// <summary>
    /// What the terminal held when its polite close ran out (PtyTermination's softGraceExpired seam): the leader as it is,
    /// whether the exit had been seen, the exit watcher thread, and every process of the terminal with its signal masks.
    /// Taken only on that path, so a close that is forced under some load nobody can reproduce says why when it happens.
    /// </summary>
    private int _leaderPid;
    private string Snapshot(string when)
    {
        var sb = new System.Text.StringBuilder($"--- {when} t={Environment.TickCount64}\n");
        try
        {
            var ls = File.ReadAllText($"/proc/{_leaderPid}/stat");
            sb.Append($"LEADER {ls[..Math.Min(ls.Length, 90)]} wchan={File.ReadAllText($"/proc/{_leaderPid}/wchan")}\n");
        }
        catch (Exception ex) { sb.Append($"LEADER {_leaderPid} gone ({ex.GetType().Name})\n"); }
        // Every PTY of this process has one (named "Watcher thread for child process <pid>", cut to 15 characters).
        var watchers = new List<string>();
        foreach (var t in Directory.EnumerateDirectories($"/proc/{Environment.ProcessId}/task"))
        {
            try
            {
                var ts = File.ReadAllText(Path.Combine(t, "stat"));
                if (!ts.Contains("(Watcher thread")) continue;
                var f = ts[(ts.LastIndexOf(')') + 2)..].Split(' ');
                watchers.Add($"{f[0]}/nice {f[16]}/{File.ReadAllText(Path.Combine(t, "wchan"))}");
            }
            catch (Exception) { }
        }
        sb.Append($"WATCHERS {watchers.Count}: {string.Join(", ", watchers.GroupBy(w => w).Select(g => $"{g.Count()}x {g.Key}"))}\n");
        foreach (var d in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(d), out var p)) continue;
            try
            {
                if (ProcSessionTable.Instance.Marker(p) != _terminal) continue;
                var stat = File.ReadAllText($"/proc/{p}/stat");
                var status = File.ReadAllLines($"/proc/{p}/status").Where(l => l.StartsWith("Sig") || l.StartsWith("ShdPnd") || l.StartsWith("State")).Select(l => l.Replace("\t", " "));
                var wchan = File.Exists($"/proc/{p}/wchan") ? File.ReadAllText($"/proc/{p}/wchan") : "?";
                var cmd = File.ReadAllText($"/proc/{p}/cmdline").Replace('\0', ' ');
                sb.Append($"{stat[..Math.Min(stat.Length, 90)]} | wchan={wchan} | {cmd} | {string.Join("; ", status)}\n");
            }
            catch (Exception) { }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Ends everything this test's terminal started, the detached jobs included (they are left running on purpose, and
    /// asserted, by the close). One pass was not enough: a loop still alive when the list was read starts its next program
    /// before its own kill lands, and that one outlived the test (the gate left two sleeps behind). So everything is
    /// stopped first, so that nothing starts anything, then killed, until a fresh list is empty.
    /// </summary>
    public void Dispose()
    {
        if (OperatingSystem.IsLinux())
        {
            var until = DateTime.UtcNow + TestTimeouts.Hang;
            for (var left = Running(); left.Count > 0 && DateTime.UtcNow < until; left = Running())
            {
                var members = left.Select(p => ProcSessionTable.Instance.Read(p)).OfType<SessionMember>().ToList();
                foreach (var m in members) ProcSessionTable.Instance.Signal(m, TerminalSession.SigStop);
                foreach (var m in members) ProcSessionTable.Instance.Signal(m, TerminalSession.SigKill);
                Thread.Sleep(20);
            }
        }
        _temp.Dispose();
    }
}
