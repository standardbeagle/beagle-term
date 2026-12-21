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
    // The deadline under test, not a production budget: what is proven is that the readers end AT
    // the deadline although an orphan still holds the pipe, so its length is immaterial. It was 2s,
    // paid twice in the serial tail.
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(500);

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
            ? ("cmd.exe", new[] { "/c", "start", "/b", "pwsh", "-NoProfile", "-Command", $"Set-Content -LiteralPath '{pidFile}' -Value $PID; Start-Sleep -Seconds 30" })
            : ("sh", new[] { "-c", $"sleep 30 & echo $! >'{pidFile}'" });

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
            var marker = Path.Combine(root, "escaped.txt");
            var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
            var script = "Start-Sleep -Milliseconds 1500; [IO.File]::WriteAllText($args[0], 'escaped')";
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ProcessRunner.RunAsync(shell, ["-NoProfile", "-NonInteractive", "-Command", script, marker],
                        cts.Token));

                await Task.Delay(TimeSpan.FromSeconds(2));
                Assert.False(File.Exists(marker), "The cancelled process survived and performed a delayed write");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
