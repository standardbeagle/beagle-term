using BeagleTerm.Utilities;
using BeagleTerm.PowerShell.Git;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Services;

// TimingSensitive (serial, after everything else): the patch-stdin test points PATH at a fake git.
// What changes nothing process-wide is in the nested Parallel class, which runs in parallel: the
// serial tail is the part of the gate no core count shortens.
[Collection("TimingSensitive")]
public sealed class ProcessRunnerSecurityTests
{
    // What is proven is that a run returns although an orphan still holds the pipe: the program itself
    // exits at once, and the readers get ReaderGrace after that. This is only how long the program may
    // take to start and exit, and costs nothing. At 500ms a loaded machine overran it, and RunAsync
    // rightly threw TimeoutException for the program.
    private static readonly TimeSpan Deadline = TestTimeouts.Hang;

    // Longer than the test waits: at 30s the orphan ended first, its pipe closed, and a run that did
    // wait for EOF returned in time to pass. The test ends it in its finally.
    private static readonly int OrphanSeconds = (int)(TestTimeouts.Hang * 2).TotalSeconds;

    private static string OrphanProgram => OperatingSystem.IsWindows() ? "pwsh" : "sleep";

    // The orphan writes its pid so the test can end it: it holds the pipe on purpose, and it outlived the test run.
    private static (string Command, IReadOnlyList<string> Arguments) OrphanHoldingStdout(string pidFile)
        => OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "start", "/b", "pwsh", "-NoProfile", "-Command", $"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep -Seconds {OrphanSeconds}" })
            : ("sh", new[] { "-c", $"sleep {OrphanSeconds} & echo $! >'{pidFile}'" });

    [SkippableFact]
    public async Task PatchStdinRunner_CancellationKillsConsumerTreeBeforeDelayedSideEffect()
    {
        Skip.If(OperatingSystem.IsWindows(),
            "The patch runner hard-codes 'git'; safely substituting an instrumented executable is POSIX-only");

        using var rootTemp = TestTempDir.Create("patch-stdin-canc");
        var root = rootTemp.Path;
        var fakeGit = Path.Combine(root, "git");
        var childPid = Path.Combine(root, "child.pid");
        var go = Path.Combine(root, "go.txt");
        var delayedMarker = Path.Combine(root, "escaped.txt");
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        using var cts = new CancellationTokenSource();
        Task<GitCommandResult>? run = null;
        static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

        try
        {
            // The child writes once it is told to, which is after the cancellation, and then ends: one that survived has
            // written before it is gone.
            File.WriteAllText(fakeGit, $"""
                #!/bin/sh
                cat >/dev/null
                (while [ ! -e {Quote(go)} ]; do sleep 0.05; done; printf escaped > {Quote(delayedMarker)}) &
                child_pid=$!
                echo "$child_pid" > {Quote(childPid + ".new")}
                mv {Quote(childPid + ".new")} {Quote(childPid)}
                wait "$child_pid"
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeGit,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("PATH",
                root + Path.PathSeparator + originalPath);

            run = new GitService().StageHunk(root,
                "diff --git a/file.txt b/file.txt\n" + new string('x', 256 * 1024), cts.Token);

            await WaitForFileAsync(childPid, TestTimeouts.Hang);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            File.WriteAllText(go, "");
            var child = int.Parse(File.ReadAllText(childPid), System.Globalization.CultureInfo.InvariantCulture);
            // On Linux a child nobody has reaped yet has ended too.
            Assert.True(SpinWait.SpinUntil(() => !(OperatingSystem.IsLinux() ? PtyHosting.PtyHostTests.Runs(child) : PtyHosting.PtyHostTests.IsAlive(child)),
                TestTimeouts.Hang), "the child never ended");
            Assert.False(File.Exists(delayedMarker),
                "The cancelled stdin consumer's child survived and performed its delayed write");
        }
        finally
        {
            cts.Cancel();
            File.WriteAllText(go, ""); // a child that survived ends too
            try
            {
                if (run is not null)
                {
                    try { await run; }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", originalPath);
            }
        }
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!File.Exists(path))
            await Task.Delay(20, cts.Token);
    }

    /// <summary>
    /// What needs no serial run: it changes nothing process-wide, and waits for outcomes, so load only
    /// makes it later. Nested so the security filter
    /// (<c>FullyQualifiedName~ProcessRunnerSecurityTests</c>, scripts/verify-current-source-security.ps1)
    /// still selects it; a nested class is its own xUnit collection and does not inherit the
    /// TimingSensitive one.
    /// </summary>
    public sealed class Parallel
    {
        [Fact]
        public async Task RunCappedAsync_DeadlineBoundsReaderWhenOrphanHoldsStdout()
        {
            var pidFile = DeliberateOrphan.NewPidFile();
            try
            {
                var (command, arguments) = OrphanHoldingStdout(pidFile);
                var run = ProcessRunner.RunCappedAsync(command, arguments, CancellationToken.None,
                    new ProcessRunner.Options { Timeout = Deadline });

                var completed = await Task.WhenAny(run, Task.Delay(TestTimeouts.Hang));

                Assert.True(completed == run,
                    "RunCappedAsync never returned: the readers awaited EOF on a pipe an orphan still holds");
                var outcome = await run;
                Assert.False(outcome.TimedOut, "the program was killed at the deadline, so no orphan was left to prove anything");
                Assert.NotNull(outcome.Stdout);
            }
            finally { DeliberateOrphan.End(pidFile, OrphanProgram); }
        }

        [Fact]
        public async Task RunAsync_DeadlineBoundsReaderWhenOrphanHoldsStdout()
        {
            var pidFile = DeliberateOrphan.NewPidFile();
            try
            {
                var (command, arguments) = OrphanHoldingStdout(pidFile);
                var run = ProcessRunner.RunAsync(command, arguments, CancellationToken.None,
                    timeout: Deadline);

                var completed = await Task.WhenAny(run, Task.Delay(TestTimeouts.Hang));

                Assert.True(completed == run,
                    "RunAsync never returned: the legacy readers awaited EOF on a pipe an orphan still holds");
                var (stdout, _, _) = await run;
                Assert.NotNull(stdout);
            }
            finally { DeliberateOrphan.End(pidFile, OrphanProgram); }
        }

        [Fact]
        public async Task TokenizedRunner_CallerCancellationKillsProcessTreeBeforeDelayedSideEffect()
        {
            using var rootTemp = TestTempDir.Create("process-runner-c");
            var root = rootTemp.Path;
            var started = Path.Combine(root, "started.txt");
            var go = Path.Combine(root, "go.txt");
            var marker = Path.Combine(root, "escaped.txt");
            var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
            static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
            // The child says it runs, then writes once it is told to, which is after the cancellation. It used to write by itself
            // after 1.5 s: a test host that saw the start later than that had nothing left to cancel. (It gives up after two
            // minutes, so a failed test leaves nothing running.) It is a script file: words after -Command are joined to the
            // command's text, so a path given there made the script a syntax error that ended at once.
            var child = Path.Combine(root, "child.ps1");
            File.WriteAllText(child, $$"""
                [IO.File]::WriteAllText({{Quote(started)}}, 'started')
                for ($i = 0; -not (Test-Path -LiteralPath {{Quote(go)}}); $i++) { if ($i -gt 2400) { exit 1 }; Start-Sleep -Milliseconds 50 }
                [IO.File]::WriteAllText({{Quote(marker)}}, 'escaped')
                """);
            using var cts = new CancellationTokenSource();

            var run = ProcessRunner.RunAsync(shell, ["-NoProfile", "-NonInteractive", "-Command",
                $"& {shell} -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {Quote(child)}; exit 0"], cts.Token);
            var running = WaitForFileAsync(started, TestTimeouts.Hang);
            if (await Task.WhenAny(run, running) == run)
                Assert.Fail($"The process ended before it was cancelled: {await run}");
            await running;
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            File.WriteAllText(go, "");
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(File.Exists(marker), "The cancelled process's child survived and performed its delayed write");
        }
    }
}
