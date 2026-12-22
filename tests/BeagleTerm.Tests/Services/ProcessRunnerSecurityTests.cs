using BeagleTerm.Utilities;
using BeagleTerm.PowerShell.Git;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Services;

// TimingSensitive (serial, after everything else): the deadline tests bound a whole run at 10s,
// which a starved thread pool could overrun, and the patch-stdin test points PATH at a fake git.
// What needs neither is in the nested Parallel class, which runs in parallel: the serial tail
// is the part of the gate no core count shortens.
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

        var root = Directory.CreateTempSubdirectory("patch-stdin-cancel-").FullName;
        var fakeGit = Path.Combine(root, "git");
        var stdinConsumed = Path.Combine(root, "stdin-consumed.txt");
        var delayedMarker = Path.Combine(root, "escaped.txt");
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        using var cts = new CancellationTokenSource();
        Task<GitCommandResult>? run = null;
        static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

        try
        {
            File.WriteAllText(fakeGit, $"""
                #!/bin/sh
                cat >/dev/null
                (: > {Quote(stdinConsumed)}; sleep 1.5; printf escaped > {Quote(delayedMarker)}) &
                child_pid=$!
                wait "$child_pid"
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeGit,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("PATH",
                root + Path.PathSeparator + originalPath);

            run = new GitService().StageHunk(root,
                "diff --git a/file.txt b/file.txt\n" + new string('x', 256 * 1024), cts.Token);

            await WaitForFileAsync(stdinConsumed, TestTimeouts.Hang);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(File.Exists(delayedMarker),
                "The cancelled stdin consumer's child survived and performed its delayed write");
        }
        finally
        {
            cts.Cancel();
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
                Directory.Delete(root, recursive: true);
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
    /// Process-tree cancellation that needs no serial run: it changes nothing process-wide, and
    /// load can only make its delayed write later, never earlier. Nested so the security filter
    /// (<c>FullyQualifiedName~ProcessRunnerSecurityTests</c>, scripts/verify-current-source-security.ps1)
    /// still selects it; a nested class is its own xUnit collection and does not inherit the
    /// TimingSensitive one.
    /// </summary>
    public sealed class Parallel
    {
        [Fact]
        public async Task TokenizedRunner_CallerCancellationKillsProcessTreeBeforeDelayedSideEffect()
        {
            var root = Directory.CreateTempSubdirectory("process-runner-cancel-").FullName;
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

            try
            {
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
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
