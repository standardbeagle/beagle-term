using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The credit window on <see cref="PtyOutputPump"/>: once the holder acks, the pump counts what it
/// sends, and the PTY's reader waits while too much is unacknowledged. Nothing else can leave the
/// reader held — not a stranger, not a client that never acks, not a stalled ack stream, not a
/// holder that went away. A held reader is a program blocked in <c>write</c>, so every way out is
/// pinned here.
/// </summary>
public class PtyOutputFlowControlTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private const int Window = 1000;
    private static readonly byte[] Chunk = Enumerable.Repeat((byte)'x', 400).ToArray();

    private static ServerClient NewClient() =>
        new(new StreamReader(new MemoryStream()), new StreamWriter(Stream.Null) { AutoFlush = true });

    private static PtyOutputPump NewPump()
    {
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 24,
            DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("process.output", "processId", "t"));
        pump.OutputAckWindow = Window;
        return pump;
    }

    /// <summary>One read loop iteration's worth: append and deliver (a confirmed send).</summary>
    private static async Task SendAsync(PtyOutputPump pump, int chunks)
    {
        for (var i = 0; i < chunks; i++)
        {
            pump.Append(Chunk, Chunk.Length);
            await pump.DeliverAsync().WaitAsync(Bound);
        }
    }

    private static Task ReaderWindow(PtyOutputPump pump) => pump.WaitForOutputWindowAsync(CancellationToken.None);

    [Fact]
    public async Task AHolderThatNeverAcks_IsNeverThrottled()
    {
        var pump = NewPump();
        await using var client = NewClient();
        pump.BindInitial(client);

        await SendAsync(pump, 10); // 4000 bytes, four windows' worth

        Assert.False(pump.OutputAcksEnabled);
        Assert.True(ReaderWindow(pump).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task OnceAcking_TheReaderWaitsPastTheWindow_AndAnAckLetsItGo()
    {
        var pump = NewPump();
        await using var client = NewClient();
        pump.BindInitial(client);
        Assert.True(pump.AckOutput(client, 0)); // turns the window on

        await SendAsync(pump, 2); // 800: inside
        Assert.True(ReaderWindow(pump).IsCompletedSuccessfully);

        await SendAsync(pump, 1); // 1200: past it
        Assert.Equal(1200, pump.UnackedOutputBytes);
        var wait = ReaderWindow(pump);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        pump.AckOutput(client, 100); // 1100: still past — keeps waiting
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        pump.AckOutput(client, 400); // 700
        await wait.WaitAsync(Bound);
        Assert.Equal(700, pump.UnackedOutputBytes);
    }

    [Fact]
    public async Task WhatWasInFlightBeforeTheFirstAck_IsNotOwed()
    {
        var pump = NewPump();
        await using var client = NewClient();
        pump.BindInitial(client);
        await SendAsync(pump, 5);

        pump.AckOutput(client, 0);
        pump.AckOutput(client, 2000); // acks for bytes sent before the window opened

        Assert.Equal(0, pump.UnackedOutputBytes); // clamped, not banked as credit
    }

    [Fact]
    public async Task OnlyTheHolder_CanAck()
    {
        var pump = NewPump();
        await using var holder = NewClient();
        await using var stranger = NewClient();
        pump.BindInitial(holder);
        pump.AckOutput(holder, 0);
        await SendAsync(pump, 3);

        Assert.False(pump.AckOutput(stranger, 1200));
        Assert.Equal(1200, pump.UnackedOutputBytes);
        Assert.False(pump.StopOutputAcks(stranger));
        Assert.True(pump.OutputAcksEnabled);
    }

    [Fact]
    public async Task NobodyAttached_NobodyCanAck()
    {
        var pump = NewPump();
        await using var client = NewClient();

        Assert.False(pump.AckOutput(client, 0));
        Assert.False(pump.OutputAcksEnabled);
    }

    [Fact]
    public async Task ReadingOnWithoutTheHolder_IsForThatBacklogOnly()
    {
        var pump = NewPump();
        await using var client = NewClient();
        pump.BindInitial(client);
        pump.AckOutput(client, 0);
        await SendAsync(pump, 3); // 1200
        var wait = ReaderWindow(pump);
        Assert.False(wait.IsCompleted);

        Assert.True(pump.StopWaitingForBacklog());

        await wait.WaitAsync(Bound);
        await SendAsync(pump, 5); // 3200, and the program writes on
        Assert.True(ReaderWindow(pump).IsCompletedSuccessfully);
        pump.AckOutput(client, 1100);
        Assert.True(ReaderWindow(pump).IsCompletedSuccessfully);
        pump.AckOutput(client, 100); // what was there then is read: 2000 left, twice the window
        wait = ReaderWindow(pump);
        Assert.False(wait.IsCompleted);
        Assert.True(pump.OutputAcksEnabled);
        pump.AckOutput(client, 1000);
        await wait.WaitAsync(Bound);
    }

    [Fact]
    public async Task ReadingOnWithoutTheHolder_WhenNothingIsHeld_ChangesNothing()
    {
        var pump = NewPump();
        await using var client = NewClient();
        Assert.False(pump.StopWaitingForBacklog());
        pump.BindInitial(client);
        Assert.False(pump.StopWaitingForBacklog());
        pump.AckOutput(client, 0);
        Assert.False(pump.StopWaitingForBacklog());
        await SendAsync(pump, 3);
        Assert.False(ReaderWindow(pump).IsCompleted);
    }

    [Fact]
    public async Task AStoppedTerminal_LetsTheReaderGo()
    {
        var pump = NewPump();
        await using var client = NewClient();
        pump.BindInitial(client);
        pump.AckOutput(client, 0);
        await SendAsync(pump, 3);
        var wait = ReaderWindow(pump);

        Assert.True(pump.StopOutputAcks(client));

        await wait.WaitAsync(Bound);
        Assert.False(pump.OutputAcksEnabled);
        await SendAsync(pump, 10);
        Assert.True(ReaderWindow(pump).IsCompletedSuccessfully);
    }

    public static TheoryData<string> WaysTheHolderLetsGo() => new() { "release", "releaseIf", "background", "claim" };

    /// <summary>A detached program runs freely: ownership is not lifetime.</summary>
    [Theory]
    [MemberData(nameof(WaysTheHolderLetsGo))]
    public async Task TheWindow_NeverOutlivesItsHolder(string how)
    {
        var pump = NewPump();
        await using var holder = NewClient();
        await using var next = NewClient();
        pump.BindInitial(holder);
        pump.AckOutput(holder, 0);
        await SendAsync(pump, 3);
        var wait = ReaderWindow(pump);

        switch (how)
        {
            case "release": pump.Release(); break;
            case "releaseIf": Assert.True(pump.ReleaseIf(holder)); break;
            case "background": pump.PauseForwarding(); break;
            case "claim":
                Assert.True(pump.TryClaim(next, takeover: holder.Id, holdForPaint: false, admit: null, out _));
                break;
        }

        await wait.WaitAsync(Bound);
        Assert.False(pump.OutputAcksEnabled);
        Assert.Equal(0, pump.UnackedOutputBytes);
    }

    [Fact]
    public async Task AnAckStreamThatStalls_TurnsFlowControlOff()
    {
        var pump = NewPump();
        pump.OutputAckStallLimit = TimeSpan.FromMilliseconds(150);
        await using var client = NewClient();
        pump.BindInitial(client);
        pump.AckOutput(client, 0);
        await SendAsync(pump, 3);

        var started = DateTime.UtcNow;
        await ReaderWindow(pump).WaitAsync(Bound);

        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(100), "released before the limit");
        Assert.False(pump.OutputAcksEnabled); // off for the claim: not re-held on the next read
        await SendAsync(pump, 10);
        Assert.True(ReaderWindow(pump).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task EveryAck_RestartsTheStallClock()
    {
        // On a fake clock: this ran on real 200 ms delays against a 300 ms limit, and a delay that
        // overran by 100 ms under full-suite load turned flow control off — the very stall it
        // asserts does not happen. Here the only time that passes is the time the test advances.
        var clock = new FakeTimeProvider();
        var pump = NewPump();
        pump.StallClock = clock;
        pump.OutputAckStallLimit = TimeSpan.FromMilliseconds(300);
        await using var client = NewClient();
        pump.BindInitial(client);
        pump.AckOutput(client, 0);
        await SendAsync(pump, 5); // 2000

        var wait = ReaderWindow(pump);
        for (var i = 0; i < 4; i++) // 800 ms of small acks, each well inside the limit
        {
            // Advance only once the reader has re-armed its timer for this wait, so each step
            // measures from the previous ack rather than from whenever the reader resumed.
            Assert.True(SpinWait.SpinUntil(() => pump.ReaderAwaitingAck, Bound), "the reader never waited");
            clock.Advance(TimeSpan.FromMilliseconds(200));
            Assert.False(wait.IsCompleted, $"released after ack {i}");
            pump.AckOutput(client, 10);
        }

        Assert.True(SpinWait.SpinUntil(() => pump.ReaderAwaitingAck, Bound), "the reader never waited");
        Assert.False(wait.IsCompleted);
        Assert.True(pump.OutputAcksEnabled);

        // The clock is live: a full limit with no ack does turn flow control off.
        clock.Advance(TimeSpan.FromMilliseconds(300));
        await wait.WaitAsync(Bound);
        Assert.False(pump.OutputAcksEnabled);
    }

    [Fact]
    public async Task AHeldReader_StopsWhenTheProcessIsTornDown()
    {
        var pump = NewPump();
        await using var client = NewClient();
        pump.BindInitial(client);
        pump.AckOutput(client, 0);
        await SendAsync(pump, 3);

        using var cts = new CancellationTokenSource();
        var wait = pump.WaitForOutputWindowAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Bound));
    }

    [Fact]
    public void Acks_NeverQueueBehindTheProcessChain()
    {
        Assert.True(DispatchOrdering.IsByteStreamInput("process.ackOutput"));
    }
}
