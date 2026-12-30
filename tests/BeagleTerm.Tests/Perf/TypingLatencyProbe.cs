using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// From a key to its echo in the window, on a link that is calculated: 10 Mbit/s, four terminals that never stop writing beside the one
/// typed in, and the product's own <see cref="OutputTurns"/> deciding who writes. The clock is calculated too, so the result is the
/// same on every machine, and a change that puts output in front of the echo fails here (docs/design/typing-latency.md).
///
/// <para>A lost packet holds everything behind it for one more round trip, as TCP does. That TCP then also sends more slowly is left
/// out: the runs over a real SSH connection show it.</para>
/// </summary>
public class TypingLatencyProbe(ITestOutputHelper output)
{
    private const double BytesPerMs = 1250;
    private const int Packet = 1400;
    private const int Line = 900;      // 4 KB of a build log, compressed
    private const int EchoLine = 40;
    private const double Tick = 0.25;

    private sealed record Run(double Median, double P95, double UsedShare);

    private static Run Simulate(double roundTrip, double loss, bool takeTurns, int keys = 150)
    {
        var clock = new FakeTimeProvider();
        var turns = new OutputTurns(clock);
        if (takeTurns) turns.Start();
        var dice = new Random(11);
        double now = 0, lineFreeAt = 0, arrivesAfter = 0;
        long carried = 0;
        var toWindow = new Queue<(double At, int Bytes, int Key)>();
        var toServer = new Queue<(double At, int Bytes, int Key)>();
        var waiting = new Task<bool>?[4];
        var owed = new long[4]; // sent and not read by the page: 512 KB hold a program up, with or without turns
        var pressed = new double[keys];
        var waited = new List<double>();
        var next = 0;
        Task<bool>? echo = null;
        var echoes = new Queue<int>();

        void Write(int bytes, int key)
        {
            turns.Sending(bytes);
            var start = Math.Max(now, lineFreeAt);
            lineFreeAt = start + bytes / BytesPerMs;
            var at = lineFreeAt + roundTrip / 2;
            for (var sent = 0; sent < bytes; sent += Packet) if (dice.NextDouble() < loss) at += roundTrip;
            arrivesAfter = Math.Max(arrivesAfter, at); // in order
            carried += bytes;
            toWindow.Enqueue((arrivesAfter, bytes, key));
        }

        while (waited.Count < keys)
        {
            while (toServer.TryPeek(out var up) && up.At <= now)
            {
                toServer.Dequeue();
                if (up.Key < 0) turns.Received(up.Bytes);
                else { turns.TypedIn("typed"); echoes.Enqueue(up.Key); }
            }
            while (toWindow.TryPeek(out var down) && down.At <= now)
            {
                toWindow.Dequeue();
                if (down.Key >= 0) waited.Add(now - pressed[down.Key]);
                else owed[-down.Key - 1] -= 4095;
                toServer.Enqueue((now + roundTrip / 2, down.Bytes, -1));
            }
            if (echoes.Count > 0 && (echo ??= turns.Take("typed", EchoLine)).IsCompleted)
            {
                Write(EchoLine, echoes.Dequeue());
                if (echo.Result) turns.Written();
                echo = null;
            }
            for (var t = 0; t < 4; t++)
            {
                // At most a few lines in one tick: what a program can write in it.
                for (var i = 0; i < 4 && owed[t] < 512 * 1024 && (waiting[t] ??= turns.Take($"log{t}", 4095)).IsCompleted; i++)
                {
                    var inTurn = waiting[t]!.Result;
                    waiting[t] = null;
                    owed[t] += 4095;
                    Write(Line, -t - 1);
                    if (inTurn) turns.Written();
                }
            }
            if (next < keys && now >= 3000 + next * 230) // the first seconds measure the link
            {
                pressed[next] = now;
                toServer.Enqueue((now + roundTrip / 2, 0, next++));
            }
            now += Tick;
            clock.Advance(TimeSpan.FromMilliseconds(Tick));
        }

        waited.Sort();
        return new(waited[keys / 2], waited[(int)(keys * 0.95)], carried / (now * BytesPerMs));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(50)]
    [InlineData(150)]
    [InlineData(300)]
    public void AnEchoWaitsBehindNoMoreThanAShortQueue_WhateverTheRoundTrip(double roundTrip)
    {
        var turns = Simulate(roundTrip, 0, takeTurns: true);
        var none = Simulate(roundTrip, 0, takeTurns: false);
        var lossy = Simulate(roundTrip, 0.01, takeTurns: true);
        var lossyNone = Simulate(roundTrip, 0.01, takeTurns: false);
        output.WriteLine($"{roundTrip} ms: {turns}; 1 % loss {lossy}; without turns {none}, 1 % loss {lossyNone}");

        Assert.InRange(turns.Median, roundTrip, roundTrip + 20);
        Assert.InRange(turns.P95, roundTrip, roundTrip + 30);
        // An echo waits for every packet in front of it, so on a full link a lost one costs it a round trip, whoever's it was, and one
        // that is lost right after costs another. No order of sending changes that: there only a letter drawn ahead is quick.
        Assert.InRange(lossy.P95, roundTrip, 3 * roundTrip + 60);
        Assert.True(lossy.Median < lossyNone.Median, $"with loss {lossy.Median} ms, without turns {lossyNone.Median} ms");
        Assert.True(none.Median > roundTrip + 200, $"without turns {none.Median} ms: this no longer tells the two apart");
        // The others must not pay for it with an idle link.
        Assert.True(turns.UsedShare > 0.8, $"only {turns.UsedShare:P0} of the link used");
    }

    /// <summary>What each of <paramref name="terminals"/> brings through in each second, as a share of the link at full speed.</summary>
    private static List<double[]> Flood(double roundTrip, string[] terminals, int seconds, double quiet = 0, Func<double, double>? speed = null,
        string? typedIn = null, double keyEvery = double.PositiveInfinity)
    {
        var clock = new FakeTimeProvider();
        var turns = new OutputTurns(clock);
        turns.Start();
        double now = 0, lineFreeAt = 0, small = 0, key = 0;
        var toWindow = new Queue<(double At, int Bytes, int Terminal)>();
        var toServer = new Queue<(double At, int Bytes)>();
        var waiting = new Task<bool>?[terminals.Length];
        var shares = Enumerable.Range(0, seconds).Select(_ => new double[terminals.Length]).ToList();
        void Write(int bytes, int terminal)
        {
            turns.Sending(bytes);
            lineFreeAt = Math.Max(now, lineFreeAt) + bytes / (BytesPerMs * (speed?.Invoke(now) ?? 1));
            toWindow.Enqueue((lineFreeAt + roundTrip / 2, bytes, terminal));
        }
        for (; now < seconds * 1000; now += Tick, clock.Advance(TimeSpan.FromMilliseconds(Tick)))
        {
            while (toServer.TryPeek(out var up) && up.At <= now) turns.Received(toServer.Dequeue().Bytes);
            while (toWindow.TryPeek(out var down) && down.At <= now)
            {
                toWindow.Dequeue();
                if (down.Terminal >= 0) shares[(int)(now / 1000)][down.Terminal] += down.Bytes / (1000 * BytesPerMs);
                toServer.Enqueue((now + roundTrip / 2, down.Bytes));
            }
            if (typedIn is not null && now >= key)
            {
                turns.TypedIn(typedIn);
                key = now + keyEvery;
            }
            if (now < quiet)
            {
                if (now >= small) { Write(300, -1); small = now + 100; } // replies to requests
                continue;
            }
            for (var t = 0; t < terminals.Length; t++)
                for (var i = 0; i < 4 && (waiting[t] ??= turns.Take(terminals[t], 4095)).IsCompleted; i++)
                {
                    var inTurn = waiting[t]!.Result;
                    waiting[t] = null;
                    Write(Line, t);
                    if (inTurn) turns.Written();
                }
        }
        return shares;
    }

    private string Shown(List<double[]> shares) => string.Join(' ', shares.Select(s => string.Join('+', s.Select(one => $"{one:P0}"))));

    [Theory]
    [InlineData(5, double.PositiveInfinity)]
    [InlineData(300, double.PositiveInfinity)]
    [InlineData(5, 100)] // and somebody types in it all the while
    [InlineData(300, 100)]
    public void ATerminalThatIsTypedInAndNeverStopsWriting_LeavesTheOthersTheirTurns(double roundTrip, double keyEvery)
    {
        var shares = Flood(roundTrip, ["typed", "a", "b"], 15, typedIn: "typed", keyEvery: keyEvery);
        output.WriteLine($"{roundTrip} ms, a key every {keyEvery} ms: {Shown(shares)}");
        foreach (var second in shares.Skip(3))
        {
            Assert.True(Math.Min(second[1], second[2]) > 0.8 * second[0], $"the others got {second[1]:P0} and {second[2]:P0}, it {second[0]:P0}");
            Assert.True(second[0] > 0.8 * Math.Max(second[1], second[2]), $"it got {second[0]:P0}, the others {second[1]:P0} and {second[2]:P0}");
            // The second in which the delay is measured without a queue carries less, the more so the longer the round trip.
            Assert.True(second.Sum() > 0.5, $"{second.Sum():P0} of the link used");
        }
        Assert.True(shares.Skip(3).Average(second => second.Sum()) > 0.9);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(150)]
    [InlineData(300)]
    public void AfterAQuietStart_AFloodHasTheLinkWithinSeconds(double roundTrip)
    {
        var shares = Flood(roundTrip, ["a"], 14, quiet: 6000);
        output.WriteLine($"{roundTrip} ms: {Shown(shares)}");
        Assert.All(shares.Skip(9), second => Assert.True(second[0] > 0.7, $"{second[0]:P0} of the link used"));
    }

    [Theory]
    [InlineData(50)]
    [InlineData(300)]
    public void ALinkThatWasSlowForAWhile_IsUsedAgainWithinSeconds(double roundTrip)
    {
        var shares = Flood(roundTrip, ["a"], 36, speed: now => now is > 5000 and < 20_000 ? 0.1 : 1);
        output.WriteLine($"{roundTrip} ms: {Shown(shares)}");
        Assert.All(shares.Skip(29), second => Assert.True(second[0] > 0.7, $"{second[0]:P0} of the link used"));
    }

    [Fact]
    public void AWindowThatNeverSaysWhatItReceived_IsNotWaitedFor()
    {
        var turns = new OutputTurns(new FakeTimeProvider());
        for (var i = 0; i < 1000; i++)
        {
            Assert.True(turns.Take("log", 4095).IsCompletedSuccessfully);
            turns.Sending(64 * 1024);
        }
    }

    [Fact]
    public async Task AWindowThatFallsSilent_IsNotWaitedFor_UntilItSpeaksAgain()
    {
        var clock = new FakeTimeProvider();
        var turns = new OutputTurns(clock);
        turns.Start();
        while (turns.Take("log", 4095) is var turn && turn.IsCompleted) { turns.Sending(8192); turns.Written(); }
        var held = turns.Take("other", 4095);
        Assert.False(held.IsCompleted);
        clock.Advance(OutputTurns.SilenceLimit);
        await held.WaitAsync(TestTimeouts.Hang);
        for (var i = 0; i < 100; i++)
        {
            Assert.True(turns.Take("log", 4095).IsCompletedSuccessfully);
            turns.Sending(8192);
        }

        // It speaks again: what was written meanwhile is counted, so the link is full.
        turns.Received(8192);
        Assert.False(turns.Take("log", 4095).IsCompleted);
        turns.Received(turns.OnItsWay);
        Assert.Equal(0, turns.Waiting);
    }

    [Fact]
    public async Task AReaderThatIsToEnd_WaitsForNoTurn()
    {
        var turns = new OutputTurns(new FakeTimeProvider());
        turns.Start();
        turns.Sending(1024 * 1024);
        using var stop = new CancellationTokenSource();
        var held = turns.TakeAsync("log", 4095, stop.Token);
        var other = turns.TakeAsync("other", 4095, default);
        Assert.False(held.IsCompleted);
        await stop.CancelAsync();
        Assert.False(await held.WaitAsync(TestTimeouts.Hang));
        Assert.False(await turns.TakeAsync("log", 4095, stop.Token).WaitAsync(TestTimeouts.Hang));
        Assert.False(other.IsCompleted);
        Assert.Equal(1, turns.Waiting);
    }

    [Fact]
    public async Task TheTerminalTypedIn_GoesFirst_AlsoWhenItWasWaiting_AndTheEndLetsAllGo()
    {
        var turns = new OutputTurns(new FakeTimeProvider());
        turns.Start();
        Assert.True(turns.Take("log", 4095).IsCompleted);
        turns.Sending(33 * 1024); // more than fits before the link is known
        turns.Written();
        var log = turns.Take("log", 4095);
        var shell = turns.Take("shell", 100);
        Assert.False(log.IsCompleted);
        Assert.False(shell.IsCompleted);
        turns.TypedIn("shell");
        Assert.False(await shell.WaitAsync(TestTimeouts.Hang));
        Assert.True(turns.Take("shell", 100).IsCompleted);
        Assert.False(log.IsCompleted);
        turns.End();
        await log.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, turns.Waiting);
    }
}
