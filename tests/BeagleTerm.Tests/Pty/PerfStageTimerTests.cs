using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Tests for the connection-stage timer that decorates <c>IProgress&lt;ConnectionProgress&gt;</c>.
///
/// Wrapping the shared progress funnel is what lets every transport's bootstrap be timed
/// without per-transport instrumentation, so the wrapper must be faithful in two ways:
/// it must not disturb the reports the frontend overlay depends on, and it must attribute
/// time to the right stage.
/// </summary>
[Collection("PerfTrace")]
public sealed class PerfStageTimerTests : IDisposable
{
    public PerfStageTimerTests()
    {
        PerfTrace.SetEnabled(true);
        PerfTrace.Reset();
    }

    public void Dispose()
    {
        PerfTrace.SetEnabled(null);
        PerfTrace.Reset();
    }

    private sealed class RecordingProgress : IProgress<ConnectionProgress>
    {
        public List<ConnectionProgress> Reports { get; } = new();
        public void Report(ConnectionProgress value) => Reports.Add(value);
    }

    [Fact]
    public void RepeatedReportsOfSameStage_ProduceOneAccumulatedSample()
    {
        // bootstrap:upload reports once per chunk. Treating each tick as a stage boundary
        // turned a single multi-second upload into hundreds of ~10ms samples, so its p95
        // read as "fast" while the real cost vanished from the report entirely.
        var inner = new RecordingProgress();
        var timer = PerfStageTimer.Wrap(inner, "host-key");

        timer!.Report(new ConnectionProgress("bootstrap:upload", "1%"));
        for (var i = 0; i < 50; i++)
            timer.Report(new ConnectionProgress("bootstrap:upload", $"{i}%"));
        timer.Report(new ConnectionProgress("bridge:connect", "connecting"));

        var uploads = PerfTrace.Snapshot().Where(s => s.Key == "bootstrap:upload").ToList();
        var upload = Assert.Single(uploads);
        Assert.Equal(1, upload.Count);

        // Every report must still reach the inner reporter — the frontend overlay renders
        // per-chunk progress from these, so coalescing must be a measurement concern only.
        Assert.Equal(52, inner.Reports.Count);
    }

    [Fact]
    public void EachDistinctStage_IsRecordedSeparately()
    {
        var timer = PerfStageTimer.Wrap(new RecordingProgress(), "host-key");

        timer!.Report(new ConnectionProgress("ssh:auth", "keys"));
        timer.Report(new ConnectionProgress("ssh:connect", "connecting"));
        timer.Report(new ConnectionProgress("bootstrap:probe", "probing"));
        ((IDisposable)timer).Dispose();

        var keys = PerfTrace.Snapshot()
            .Where(s => s.Op == "connect.stage")
            .Select(s => s.Key)
            .ToHashSet();

        // "pre" is the window before the first stage report — manager bookkeeping.
        Assert.Contains("pre", keys);
        Assert.Contains("ssh:auth", keys);
        Assert.Contains("ssh:connect", keys);
        // The final stage is closed by Dispose, not by a following report.
        Assert.Contains("bootstrap:probe", keys);
    }

    [Fact]
    public void Dispose_RecordsConnectTotalKeyedByConnection()
    {
        var timer = PerfStageTimer.Wrap(new RecordingProgress(), "testuser@host:2232");
        timer!.Report(new ConnectionProgress("ssh:auth", "keys"));
        ((IDisposable)timer).Dispose();

        var total = Assert.Single(PerfTrace.Snapshot(), s => s.Op == "connect.total");
        Assert.Equal("testuser@host:2232", total.Key);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var timer = PerfStageTimer.Wrap(new RecordingProgress(), "host-key");
        ((IDisposable)timer!).Dispose();
        ((IDisposable)timer!).Dispose();

        // A second dispose must not add a second connect.total — callers dispose in a
        // finally block that can run alongside other cleanup paths.
        var total = Assert.Single(PerfTrace.Snapshot(), s => s.Op == "connect.total");
        Assert.Equal(1, total.Count);
    }

    [Fact]
    public void WhenPerfDisabled_WrapReturnsInnerUnchanged()
    {
        PerfTrace.SetEnabled(false);

        var inner = new RecordingProgress();
        var wrapped = PerfStageTimer.Wrap(inner, "host-key");

        // Zero-cost when off: no decorator is allocated at all, so transports report
        // straight through to the frontend as if the timer did not exist.
        Assert.Same(inner, wrapped);
        PerfStageTimer.DisposeIfTimer(wrapped); // must be a no-op, not a cast failure
        Assert.Empty(PerfTrace.Snapshot());
    }

    [Fact]
    public void Wrap_ToleratesNullInner()
    {
        // Transports are called with a null progress reporter on paths that don't surface
        // connection UI; timing must still work there.
        var timer = PerfStageTimer.Wrap(null, "host-key");
        timer!.Report(new ConnectionProgress("wsl:probe", "probing"));
        ((IDisposable)timer).Dispose();

        Assert.Contains(PerfTrace.Snapshot(), s => s.Key == "wsl:probe");
    }
}
