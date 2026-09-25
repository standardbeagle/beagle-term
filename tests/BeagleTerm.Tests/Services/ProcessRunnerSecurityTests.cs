using BeagleTerm.Utilities;
using BeagleTerm.PowerShell.Git;
using Xunit;

namespace BeagleTerm.Tests.Services;

[Collection("TimingSensitive")]
public sealed class ProcessRunnerSecurityTests
{
    [Fact]
    public async Task RunCappedAsync_DeadlineBoundsReaderWhenOrphanHoldsStdout()
    {
        var (command, arguments) = OrphanHoldingStdout();
        var run = ProcessRunner.RunCappedAsync(command, arguments, CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(2) });

        var completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.True(completed == run,
            "RunCappedAsync never returned: the readers awaited EOF on a pipe an orphan still holds");
        var outcome = await run;
        Assert.NotNull(outcome.Stdout);
    }

    [Fact]
    public async Task RunAsync_DeadlineBoundsReaderWhenOrphanHoldsStdout()
    {
        var (command, arguments) = OrphanHoldingStdout();
        var run = ProcessRunner.RunAsync(command, arguments, CancellationToken.None,
            timeout: TimeSpan.FromSeconds(2));

        var completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.True(completed == run,
            "RunAsync never returned: the legacy readers awaited EOF on a pipe an orphan still holds");
        var (stdout, _, _) = await run;
        Assert.NotNull(stdout);
    }

    private static (string Command, IReadOnlyList<string> Arguments) OrphanHoldingStdout()
        => OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "start", "/b", "pwsh", "-NoProfile", "-Command", "Start-Sleep -Seconds 30" })
            : ("sh", new[] { "-c", "sleep 30 &" });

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

            await WaitForFileAsync(stdinConsumed, TimeSpan.FromSeconds(5));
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
}
