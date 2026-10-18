using System.Collections.Concurrent;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The one exited-PTY retention rule both id-spaces run (<see cref="ExitedPtyRetention"/>). The
/// per-id-space suites (<see cref="ExitedProcessReapTests"/>, <see cref="ExitedSessionReapTests"/>)
/// pin how each type spells "exited"; these pin the mechanism itself, over a holder whose
/// answer the test controls.
/// </summary>
public class ExitedPtyRetentionTests
{
    private static readonly DateTime Cutoff = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Reap_TakesOnlyHoldersWhoseExitWasFinalBeforeTheCutoff()
    {
        var holders = new ConcurrentDictionary<string, FakeHolder>
        {
            ["old"] = new(Cutoff.AddMinutes(-1)),
            ["at-cutoff"] = new(Cutoff),           // the window is half-open: kept
            ["recent"] = new(Cutoff.AddMinutes(1)),
            ["alive"] = new(null),                 // running, detached, backgrounded, mid-drain
        };
        var all = holders.ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.Equal(1, ExitedPtyRetention.Reap(holders, Cutoff));

        Assert.Equal(new[] { "alive", "at-cutoff", "recent" }, holders.Keys.Order());
        Assert.True(all["old"].Disposed);
        Assert.False(all["at-cutoff"].Disposed);
        Assert.False(all["recent"].Disposed);
        Assert.False(all["alive"].Disposed);
    }

    [Fact]
    public void Reap_NeverTakesAHolderThatHasNotExited_HoweverLateTheCutoff()
    {
        var holders = new ConcurrentDictionary<string, FakeHolder> { ["alive"] = new(null) };

        Assert.Equal(0, ExitedPtyRetention.Reap(holders, DateTime.MaxValue));
        Assert.False(holders["alive"].Disposed);
    }

    [Fact]
    public void Reap_RunsOnRemovedAfterRemovalAndBeforeDispose()
    {
        var holders = new ConcurrentDictionary<string, FakeHolder> { ["gone"] = new(Cutoff.AddHours(-1)) };
        var seen = new List<string>();

        ExitedPtyRetention.Reap(holders, Cutoff, h =>
        {
            seen.Add($"removed={!holders.ContainsKey("gone")} disposed={h.Disposed}");
        });

        Assert.Equal(new[] { "removed=True disposed=False" }, seen);
    }

    [Fact]
    public void Reap_CountsAndRemovesAHolderWhoseDisposeThrows()
    {
        var holders = new ConcurrentDictionary<string, FakeHolder>
        {
            ["bad"] = new(Cutoff.AddHours(-1)) { ThrowOnDispose = true },
            ["good"] = new(Cutoff.AddHours(-1)),
        };

        Assert.Equal(2, ExitedPtyRetention.Reap(holders, Cutoff));
        Assert.Empty(holders);
    }

    [Fact]
    public void Reap_IsIdempotent_AndDisposesEachHolderOnce()
    {
        var holder = new FakeHolder(Cutoff.AddHours(-1));
        var holders = new ConcurrentDictionary<string, FakeHolder> { ["gone"] = holder };

        Assert.Equal(1, ExitedPtyRetention.Reap(holders, Cutoff));
        Assert.Equal(0, ExitedPtyRetention.Reap(holders, Cutoff));
        Assert.Equal(1, holder.DisposeCount);
    }

    private sealed class FakeHolder(DateTime? exitFinalisedAt) : IExitedPtyHolder
    {
        public DateTime? ExitFinalisedAt { get; } = exitFinalisedAt;
        public bool ThrowOnDispose { get; init; }
        public int DisposeCount { get; private set; }
        public bool Disposed => DisposeCount > 0;

        public void Dispose()
        {
            DisposeCount++;
            if (ThrowOnDispose) throw new IOException("fd already gone");
        }
    }
}
