using System.Diagnostics;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// A run listing whose program says nothing ends at its deadline, the program with it. On Windows a pipe read that has begun
/// does not hear its token, so one hung <c>tman ls</c> held a machine's history back until the daemon restarted (2026-12-24).
/// </summary>
public sealed class TmanStreamDeadlineTests
{
    private static Process LongRunning()
    {
        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "ping" : "sleep")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var a in OperatingSystem.IsWindows() ? new[] { "-n", "3600", "127.0.0.1" } : ["3600"]) info.ArgumentList.Add(a);
        return Process.Start(info)!;
    }

    [Fact]
    public async Task AReadThatNeverHearsItsToken_StillEndsAtTheDeadline_AndItsProgramIsStopped()
    {
        var program = LongRunning();
        using var watched = Process.GetProcessById(program.Id);
        var never = new TaskCompletionSource();
        var silence = TimeSpan.FromMilliseconds(200);   // the deadline under test, not a limit on the test
        var ended = TmanExec.ReadWithinAsync(program, (_, _) => never.Task, silence, TestTimeouts.Hang, CancellationToken.None);
        var r = await ended.WaitAsync(TestTimeouts.Hang);
        Assert.True(r.TimedOut);
        await watched.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
    }
}
