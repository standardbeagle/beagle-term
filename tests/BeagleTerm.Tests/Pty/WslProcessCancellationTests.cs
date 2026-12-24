using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A cancelled WSL bootstrap must not leave its child process running.
///
/// <para>The kill used to be filtered on <c>when (!ct.IsCancellationRequested)</c>, so it ran only
/// for the inner STAGE timeout. When the CALLER cancelled — CancelConnect, the manager's outer
/// connect deadline, GUI teardown — the exception propagated through <c>using var process</c>,
/// which disposes the <see cref="Process"/> OBJECT without terminating the child. The daemon-start
/// snippet blocks in-shell for up to 30s and the cold-boot warm-up runs tens of seconds, so a
/// cancelled connect reliably left a live wsl.exe/sh -c behind — the orphan accumulation AGENTS.md
/// names as the cause of the recurring build-lock and port collisions.</para>
/// </summary>
public class WslProcessCancellationTests
{
    /// <summary>A child that outlives any reasonable test unless it is killed.</summary>
    private static Process StartLongLivedChild()
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("ping -n 60 127.0.0.1 > nul");
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("sleep 60");
        }

        return Process.Start(psi)!;
    }

    private static async Task<bool> WaitForExitAsync(Process process)
    {
        using var cts = TestTimeouts.HangToken();
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [Fact]
    public async Task CallerCancellation_KillsTheChild_AndStaysACancellation()
    {
        using var caller = new CancellationTokenSource();
        using var process = StartLongLivedChild();

        var run = WslConnection.RunProcessKillingOnCancelAsync<string>(
            process, caller.Token, timeoutMs: 60_000, stage: "daemon-start",
            body: async () =>
            {
                await process.WaitForExitAsync(caller.Token);
                return "never";
            });

        caller.CancelAfter(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        // The point of the fix: the child is gone, not merely un-awaited.
        Assert.True(await WaitForExitAsync(process), "the wsl.exe child was orphaned");
    }

    [Fact]
    public async Task StageTimeout_KillsTheChild_AndIsRestatedAsATimeout()
    {
        // The path that already worked, pinned so the wider catch does not lose its message.
        using var stage = new CancellationTokenSource(100);
        using var process = StartLongLivedChild();

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            WslConnection.RunProcessKillingOnCancelAsync<string>(
                process, CancellationToken.None, timeoutMs: 30_000, stage: "probe",
                body: async () =>
                {
                    await process.WaitForExitAsync(stage.Token);
                    return "never";
                }));

        Assert.Contains("probe", ex.Message);
        Assert.True(await WaitForExitAsync(process), "the wsl.exe child was orphaned");
    }
}
