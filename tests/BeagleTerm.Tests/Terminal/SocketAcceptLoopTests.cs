using System.Net.Sockets;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// The terminal and control sockets' accept loops retried a failing accept at once and logged only
/// to <c>Debug.WriteLine</c>: a persistent failure (EMFILE) spun a core with no trace. They share one
/// loop now that backs off, says so once, and says when it recovers.
/// </summary>
public class SocketAcceptLoopTests
{
    [Fact]
    public async Task AFailingAccept_BacksOff_Doubling_ToTheCap_AndLogsOncePerStreak()
    {
        using var cts = new CancellationTokenSource();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var attempts = 0;

        await SocketAcceptLoop.RunAsync(
            _ =>
            {
                if (++attempts > 8) cts.Cancel();
                throw new SocketException((int)SocketError.TooManyOpenSockets);
            },
            _ => ValueTask.CompletedTask, "test socket", cts.Token,
            delay: (d, _) => { delays.Add(d); return Task.CompletedTask; },
            log: logs.Add).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(
            new[] { 50, 100, 200, 400, 800, 1600, 2000, 2000 }.Select(ms => TimeSpan.FromMilliseconds(ms)),
            delays.Take(8));
        Assert.Single(logs);
        Assert.Contains("test socket", logs[0]);
    }

    [Fact]
    public async Task ASuccess_ResetsTheBackoff_AndReportsTheRecovery()
    {
        using var cts = new CancellationTokenSource();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var attempts = 0;

        await SocketAcceptLoop.RunAsync(
            _ =>
            {
                attempts++;
                if (attempts == 3) return ValueTask.FromResult(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
                if (attempts > 4) cts.Cancel();
                throw new SocketException((int)SocketError.TooManyOpenSockets);
            },
            s => { s.Dispose(); return ValueTask.CompletedTask; }, "test socket", cts.Token,
            delay: (d, _) => { delays.Add(d); return Task.CompletedTask; },
            log: logs.Add).WaitAsync(TestTimeouts.Hang);

        // Two failures, a success, then the next failure starts over at the first step.
        Assert.Equal(TimeSpan.FromMilliseconds(50), delays[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(100), delays[1]);
        Assert.Equal(TimeSpan.FromMilliseconds(50), delays[2]);
        Assert.Contains(logs, l => l.Contains("accepting again after 2", StringComparison.Ordinal));
    }
}
