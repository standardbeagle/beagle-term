using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Closing a terminal whose interactive bash runs a loop, with the hangup made to arrive at a chosen instant inside bash:
/// a preloaded library holds bash right before one libc call until the hangup is there, then lets it make the call.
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
        static int done;
        static void at(const char *call) {
            const char *want = getenv("HOLD_AT"), *arm = getenv("HOLD_ARM"), *held = getenv("HOLD_HELD");
            if (done || !want || !arm || !held || strcmp(want, call) || getpid() != getpgrp() || getpid() == getsid(0) == !!getenv("HOLD_JOB") || access(arm, F_OK)) return;
            done = 1;
            close(open(held, O_CREAT | O_WRONLY, 0600));
            for (int i = 0; i < 4000; i++) {           /* the hangup is here once it waits, or its handler ran */
                sigset_t p; struct timespec t = { 0, 5000000 };
                if (!sigpending(&p) && sigismember(&p, SIGHUP)) return;
                if (nanosleep(&t, 0) && errno == EINTR) return;
            }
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
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-close-").FullName;
    private readonly string _terminal = Guid.NewGuid().ToString("N");

    private string At(string name) => Path.Combine(_dir, name);

    private async Task<IPtyConnection> BashAsync(string line, bool asJob, string? holdAt = null)
    {
        var env = new Dictionary<string, string> { [SessionManagerInstance.ProcessIdEnvVar] = _terminal };
        if (holdAt is not null)
        {
            (env["LD_PRELOAD"], env["HOLD_AT"], env["HOLD_ARM"], env["HOLD_HELD"]) = (BuildHold(), holdAt, At("arm"), At("held"));
        }
        if (asJob) env["HOLD_JOB"] = "1";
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
        var psi = new ProcessStartInfo("gcc") { ArgumentList = { "-shared", "-fPIC", "-w", "-o", At("hold.so"), At("hold.c"), "-ldl" }, RedirectStandardError = true };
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
    public async Task ClosingATerminal_WhereverBashIsInItsLoop_EndsBashAndWhatTheLoopStarted(string call, bool asJob)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/gcc"), "needs Linux and gcc");
        using var pty = await BashAsync($"while :; do sleep 1; {ArmHold}; sleep 600; done", asJob, call);
        await UntilAsync(() => File.Exists(At("held")), $"bash at {call}");

        var outcome = PtyTermination.Terminate(pty, Grace, Grace);

        Assert.Equal(PtyTermination.Outcome.Exited, outcome);
        await UntilAsync(() => Running().Count == 0, "everything the loop started to end");
    }

    [SkippableFact]
    public async Task ClosingATerminal_WhoseShellWaitsForItsLoopsProgram_EndsBoth()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "needs Linux");
        using var pty = await BashAsync("while :; do touch started; sleep 600; done", asJob: true);
        await UntilAsync(() => File.Exists(At("started")) && Running().Count == 3, "the loop");

        Assert.Equal(PtyTermination.Outcome.Exited, PtyTermination.Terminate(pty, Grace, Grace));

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

        Assert.Equal(PtyTermination.Outcome.Exited, PtyTermination.Terminate(pty, Grace, Grace));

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

        var outcome = PtyTermination.Terminate(pty, TimeSpan.FromMilliseconds(400), Grace);

        Assert.Equal(PtyTermination.Outcome.Forced, outcome);
        await UntilAsync(() => Running().Count <= 1, "bash and its program to end");
        Assert.Equal([Job("setsid")], Running());
    }

    public void Dispose()
    {
        if (OperatingSystem.IsLinux())
            foreach (var pid in Running())
                if (ProcSessionTable.Instance.Read(pid) is { } m) ProcSessionTable.Instance.Signal(m, TerminalSession.SigKill);
        Directory.Delete(_dir, recursive: true);
    }
}
