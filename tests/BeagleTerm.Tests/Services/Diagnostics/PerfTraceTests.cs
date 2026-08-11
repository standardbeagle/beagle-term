using BeagleTerm.Services.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.Services.Diagnostics;

/// <summary>
/// Tests for the latency recorder behind the connection/typing/command profiling harness.
///
/// Uses the runtime override rather than BEAGLE_TRACE so tests don't depend on (or mutate)
/// process env state shared with <see cref="BeagleTrace"/>.
/// </summary>
[Collection("PerfTrace")]
public sealed class PerfTraceTests : IDisposable
{
    public PerfTraceTests()
    {
        PerfTrace.SetEnabled(true);
        PerfTrace.Reset();
    }

    public void Dispose()
    {
        PerfTrace.SetEnabled(null);
        PerfTrace.Reset();
    }

    [Fact]
    public void Record_WhenDisabled_KeepsRingEmpty()
    {
        PerfTrace.SetEnabled(false);
        PerfTrace.Record("op.disabled", 5_000);

        Assert.Empty(PerfTrace.Snapshot());
    }

    [Fact]
    public void SetEnabled_Null_FallsBackToEnvGate()
    {
        // BEAGLE_TRACE is not set in the test process, so clearing the override disables.
        PerfTrace.SetEnabled(null);
        Assert.False(PerfTrace.IsEnabled);
    }

    [Fact]
    public void Record_ConvertsMicrosecondsToMilliseconds()
    {
        PerfTrace.Record("op.units", 2_500);

        var stats = Assert.Single(PerfTrace.Snapshot());
        Assert.Equal("op.units", stats.Op);
        Assert.Equal(1, stats.Count);
        Assert.Equal(2.5, stats.P50Ms, precision: 3);
    }

    [Fact]
    public void Snapshot_BucketsByOpAndKeySeparately()
    {
        // The whole point of keyed buckets: a slow connect stage must not be averaged
        // into a fast one just because they share the op name.
        PerfTrace.Record("connect.stage", 1_000, "ssh:auth");
        PerfTrace.Record("connect.stage", 900_000, "bootstrap:deploy");

        var stats = PerfTrace.Snapshot();
        Assert.Equal(2, stats.Count);

        var auth = Assert.Single(stats, s => s.Key == "ssh:auth");
        var deploy = Assert.Single(stats, s => s.Key == "bootstrap:deploy");
        Assert.Equal(1.0, auth.P50Ms, precision: 3);
        Assert.Equal(900.0, deploy.P50Ms, precision: 3);
    }

    [Fact]
    public void Snapshot_OrdersBySlowestP95First()
    {
        PerfTrace.Record("op.fast", 1_000);
        PerfTrace.Record("op.slow", 50_000);
        PerfTrace.Record("op.medium", 10_000);

        var ops = PerfTrace.Snapshot().Select(s => s.Op).ToList();
        Assert.Equal(new[] { "op.slow", "op.medium", "op.fast" }, ops);
    }

    [Fact]
    public void Snapshot_ComputesPercentilesOverAllSamples()
    {
        // 1..100 ms. Nearest-rank p50 is the 50th value, p95 the 95th.
        for (var i = 1; i <= 100; i++)
            PerfTrace.Record("op.dist", i * 1_000);

        var stats = Assert.Single(PerfTrace.Snapshot());
        Assert.Equal(100, stats.Count);
        Assert.Equal(50.0, stats.P50Ms, precision: 3);
        Assert.Equal(95.0, stats.P95Ms, precision: 3);
        Assert.Equal(100.0, stats.MaxMs, precision: 3);
        Assert.Equal(50.5, stats.MeanMs, precision: 3);
    }

    [Fact]
    public void Ring_WrapsAtCapacityAndKeepsMostRecent()
    {
        // Fill past capacity with a slow prefix then a fast suffix. If the ring failed to
        // evict, the old slow samples would still drag the max up.
        for (var i = 0; i < PerfTrace.RingCapacity; i++)
            PerfTrace.Record("op.wrap", 900_000);
        for (var i = 0; i < PerfTrace.RingCapacity; i++)
            PerfTrace.Record("op.wrap", 1_000);

        var stats = Assert.Single(PerfTrace.Snapshot());
        Assert.Equal(PerfTrace.RingCapacity, stats.Count);
        Assert.Equal(1.0, stats.MaxMs, precision: 3);
    }

    [Fact]
    public void Span_RecordsElapsedTime()
    {
        using (var span = PerfTrace.Span("op.span"))
        {
            Thread.Sleep(20);
            span.Dispose();
        }

        var stats = Assert.Single(PerfTrace.Snapshot(), s => s.Op == "op.span");
        // Generous lower bound only — sleep resolution and CI jitter make an upper bound flaky.
        Assert.True(stats.MaxMs >= 10, $"expected >=10ms, got {stats.MaxMs}");
    }

    [Fact]
    public void Span_WhenDisabled_IsInertAndRecordsNothing()
    {
        PerfTrace.SetEnabled(false);

        // default(Scope) has a null op; disposing must not throw nor record.
        using (PerfTrace.Span("op.inert")) { }

        Assert.Empty(PerfTrace.Snapshot());
    }

    [Fact]
    public void Events_WithoutKey_MergesAllKeysOfThatOp()
    {
        PerfTrace.Record("rpc.wait", 1_000, "sm.exec");
        PerfTrace.Record("rpc.wait", 2_000, "health");
        PerfTrace.Record("other.op", 3_000);

        var merged = PerfTrace.Events("rpc.wait");
        Assert.Equal(2, merged.Count);
        Assert.All(merged, e => Assert.Contains(e.Key, new[] { "sm.exec", "health" }));
    }

    [Fact]
    public void Events_WithKey_ReturnsOnlyThatBucket()
    {
        PerfTrace.Record("rpc.wait", 1_000, "sm.exec");
        PerfTrace.Record("rpc.wait", 2_000, "health");

        var only = PerfTrace.Events("rpc.wait", key: "health");
        var sample = Assert.Single(only);
        Assert.Equal("health", sample.Key);
        Assert.Equal(2.0, sample.DurationMs, precision: 3);
    }

    [Fact]
    public void Ops_CollapsesKeysToDistinctOpNames()
    {
        PerfTrace.Record("connect.stage", 1_000, "a");
        PerfTrace.Record("connect.stage", 1_000, "b");
        PerfTrace.Record("connect.total", 1_000, "local");

        var ops = PerfTrace.Ops().OrderBy(o => o).ToList();
        Assert.Equal(new[] { "connect.stage", "connect.total" }, ops);
    }

    [Fact]
    public void Reset_DropsEverything()
    {
        PerfTrace.Record("op.x", 1_000);
        PerfTrace.Reset();

        Assert.Empty(PerfTrace.Snapshot());
        Assert.Empty(PerfTrace.Ops());
    }
}

/// <summary>
/// PerfTrace is a process-global recorder behind a process-global enable flag. These tests turn
/// that flag ON, so while they run ANY other test that happens to exercise an instrumented path
/// (e.g. MessageDispatcher's "msg.dispatch"/"msg.in" spans) writes into the same ring — and the
/// whole-snapshot assertions here (Assert.Single, Assert.Empty, the p95 ordering) then see
/// foreign ops. Same shape as <c>BeagleTraceCollection</c>: the isolation problem is a
/// process-global the test must mutate, not shared state between the tests themselves.
///
/// Without this definition the [Collection("PerfTrace")] name binds to an implicit collection
/// that only serializes classes WITHIN it, leaving the cross-collection race wide open.
/// </summary>
[CollectionDefinition("PerfTrace", DisableParallelization = true)]
public sealed class PerfTraceCollection { }
