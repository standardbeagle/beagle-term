using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A frozen UI thread must leave a named line in the log — while it is frozen and when it ends —
/// instead of only the next message that needed it. Lower bounds and outcomes only (test-hygiene
/// R3): a stall is simulated by a UI "thread" that does not run the probe's work until released.
/// </summary>
public sealed class UiResponsivenessProbeTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task AStall_IsReportedWhileItLasts_AndAgainWithItsLengthWhenItEnds()
    {
        using var release = new ManualResetEventSlim();
        var lines = new List<string>();
        var ongoing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invokes = 0;

        using var probe = new UiResponsivenessProbe(
            work =>
            {
                // The first probe meets a frozen UI thread; later ones are answered at once.
                if (Interlocked.Increment(ref invokes) == 1) release.Wait(Bound);
                work();
            },
            () => "backlog 7 msg",
            line =>
            {
                lock (lines) lines.Add(line);
                if (line.Contains("so far")) ongoing.TrySetResult();
                else if (line.Contains("was unresponsive")) ended.TrySetResult();
            },
            interval: TimeSpan.FromMilliseconds(20),
            threshold: TimeSpan.FromMilliseconds(200),
            reportEvery: TimeSpan.FromMinutes(1));
        probe.Start();

        // Reported during the stall, although the probe that measures it has not returned.
        await ongoing.Task.WaitAsync(Bound);
        Assert.False(ended.Task.IsCompleted);

        release.Set();
        // The closing line is written although the rate limit (a minute) has not elapsed: a stall
        // that was reported as ongoing always gets its length.
        await ended.Task.WaitAsync(Bound);

        string closing;
        lock (lines) closing = lines.Single(l => l.Contains("was unresponsive"));
        Assert.Contains("backlog 7 msg", closing);
        var ms = int.Parse(System.Text.RegularExpressions.Regex.Match(closing, @"unresponsive for (\d+)ms").Groups[1].Value);
        Assert.True(ms >= 200, $"reported {ms}ms for a stall held past the 200ms threshold");
    }

    [Fact]
    public async Task Minimized_ProbesOnItsLongInterval_AndARestoreResumesAtOnce()
    {
        var invokes = 0;
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var probe = new UiResponsivenessProbe(
            work => { if (Interlocked.Increment(ref invokes) >= 3) resumed.TrySetResult(); work(); },
            () => "", _ => { },
            interval: TimeSpan.FromMilliseconds(10),
            minimizedInterval: TimeSpan.FromHours(1),
            reportEvery: TimeSpan.FromMinutes(1));
        probe.SetMinimized(true);
        probe.Start();
        // Minimized: the wait is the hour-long one, so nothing is asked of the UI thread.
        await Task.Delay(300);
        Assert.Equal(0, Volatile.Read(ref invokes));
        // Restored: the hour-long wait ends now, not in an hour.
        probe.SetMinimized(false);
        await resumed.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task AResponsiveUiThread_LeavesNoLine()
    {
        var lines = 0;
        var probes = 0;
        var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var probe = new UiResponsivenessProbe(
            work => { work(); if (Interlocked.Increment(ref probes) >= 10) enough.TrySetResult(); },
            () => "",
            _ => Interlocked.Increment(ref lines),
            interval: TimeSpan.FromMilliseconds(10),
            // Far above any scheduling hiccup, so a loaded test host cannot make this flaky.
            threshold: TimeSpan.FromSeconds(30),
            memoryEvery: TimeSpan.Zero);
        probe.Start();

        await enough.Task.WaitAsync(Bound);
        Assert.Equal(0, Volatile.Read(ref lines));
    }

    [Fact]
    public async Task MemoryIsWrittenOnItsOwnSchedule_StalledOrNot()
    {
        var memory = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var probe = new UiResponsivenessProbe(
            work => work(),
            () => "",
            line => { if (line.Contains("memory:")) memory.TrySetResult(line); },
            interval: TimeSpan.FromMilliseconds(10),
            threshold: TimeSpan.FromSeconds(30),
            memoryEvery: TimeSpan.FromMilliseconds(50));
        probe.Start();

        var line = await memory.Task.WaitAsync(Bound);
        Assert.Contains("private", line);
        Assert.Contains("gen2", line);
        Assert.Contains("LOH", line);
        Assert.Contains("handles", line);
    }

    [Fact]
    public void DescribeProcess_NamesTheBacklogAndTheMemory()
    {
        var text = UiResponsivenessProbe.DescribeProcess(3, 4096);
        Assert.Contains("outbound backlog 3 msg / 4096 chars", text);
        Assert.Contains("GC heap", text);
        Assert.Contains("private", text);
    }
}
