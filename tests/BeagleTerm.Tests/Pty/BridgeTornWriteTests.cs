using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A write cut off part-way through a frame ends the bridge; nothing is ever written after half a frame.
///
/// <para>The fault: a send's deadline (or the caller's token) reached the socket write itself. A write cancelled after
/// some of its bytes went out left half a line on the wire, and the next send, a keystroke say, was appended to it: the
/// daemon read one malformed line, answered it with a parse error nobody was waiting for, and both requests were lost
/// with no sign of why. The write is injected: it puts out the first half of the line and then throws, as a cancelled
/// socket write does.</para>
/// </summary>
public class BridgeTornWriteTests
{
    private sealed class TearingWire
    {
        private readonly StringBuilder _wire = new();
        public int Writes;
        public string Wire { get { lock (_wire) return _wire.ToString(); } }

        public Task WriteLine(string line, CancellationToken ct)
        {
            if (Interlocked.Increment(ref Writes) == 1)
            {
                lock (_wire) _wire.Append(line[..(line.Length / 2)]);
                throw new OperationCanceledException("the write's deadline passed part-way through");
            }
            lock (_wire) _wire.Append(line).Append('\n');
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AWriteCutOffMidFrame_EndsTheBridge_AndNothingIsWrittenAfterIt()
    {
        var wire = new TearingWire();
        var reads = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var bridge = new SessionBridge(_ => reads.Task, wire.WriteLine, "test");
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Disconnected += (_, _) => disconnected.TrySetResult();
        bridge.StartReading();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bridge.SendNotificationAsync("process.write", new { data = "first" }).WaitAsync(TestTimeouts.Hang));

        // The next send must not follow half a frame onto the wire.
        await Assert.ThrowsAsync<IOException>(() =>
            bridge.SendNotificationAsync("process.write", new { data = "second" }).WaitAsync(TestTimeouts.Hang));
        Assert.Equal(1, Volatile.Read(ref wire.Writes));
        Assert.DoesNotContain("second", wire.Wire);

        // And the bridge says it is gone, so its owner reconnects instead of writing into a corrupt stream.
        await disconnected.Task.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task ASendCancelledWhileWaitingItsTurn_LeavesTheBridgeWorking()
    {
        var lines = new List<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        using var bridge = new SessionBridge(_ => new TaskCompletionSource<string?>().Task, async (line, ct) =>
        {
            if (first) { first = false; await gate.Task.WaitAsync(TestTimeouts.Hang); }
            lock (lines) lines.Add(line);
        }, "test");
        bridge.StartReading();

        var holding = bridge.SendNotificationAsync("a");
        using var cts = new CancellationTokenSource();
        var waiting = bridge.SendNotificationAsync("b", ct: cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TestTimeouts.Hang));
        gate.SetResult();
        await holding.WaitAsync(TestTimeouts.Hang);

        // Nothing of "b" went out, so nothing is torn: the bridge carries on.
        await bridge.SendNotificationAsync("c").WaitAsync(TestTimeouts.Hang);
        lock (lines)
        {
            Assert.Equal(["a", "c"], lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("method").GetString()!));
        }
    }

    /// <summary>A wire whose first write is out only in part until <see cref="Release"/>, and stops there if its token is cancelled.</summary>
    private sealed class SlowWire
    {
        private readonly List<string> _lines = [];
        private int _writes;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Methods
        {
            get { lock (_lines) return [.. _lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("method").GetString()!)]; }
        }

        public async Task WriteLine(string line, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            lock (_lines) _lines.Add(line);
        }
    }

    /// <summary>
    /// A caller giving up is ordinary (a superseded completion), and it is about that caller's request alone. The frame that
    /// has started is written whole, the caller is released at once, and the link to the host, with every terminal on it,
    /// stays. Passing the caller's token to the write closed the bridge for a cancelled completion.
    /// </summary>
    [Fact]
    public async Task ACallerCancellingMidWrite_IsReleasedAtOnce_AndTheFrameIsWrittenWhole()
    {
        var wire = new SlowWire();
        using var bridge = new SessionBridge(_ => new TaskCompletionSource<string?>().Task, wire.WriteLine, "test");
        var disconnected = 0;
        bridge.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);
        bridge.StartReading();
        using var cts = new CancellationTokenSource();

        var request = bridge.SendRequestAsync("sm.completions", ct: cts.Token);
        await wire.Started.Task.WaitAsync(TestTimeouts.Hang);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TestTimeouts.Hang));
        Assert.False(bridge.IsClosed, "a caller's cancel closed the bridge");

        var next = bridge.SendNotificationAsync("process.write");
        wire.Release.SetResult();
        await next.WaitAsync(TestTimeouts.Hang);

        // The request reached the daemon after all, so the daemon is told it was given up on.
        Assert.Equal(["$/cancelRequest", "process.write", "sm.completions"], wire.Methods.Order(StringComparer.Ordinal));
        Assert.Equal("sm.completions", wire.Methods[0]);
        Assert.Equal(0, Volatile.Read(ref disconnected));
    }

    /// <summary>The write's own deadline still ends a wire that takes nothing, whoever else has given up by then.</summary>
    [Fact]
    public async Task AWriteThatNeverFinishes_EndsTheBridge_AtItsOwnDeadline()
    {
        var wire = new SlowWire();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var bridge = new SessionBridge(_ => new TaskCompletionSource<string?>().Task, wire.WriteLine, "test", clock);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Disconnected += (_, _) => disconnected.TrySetResult();
        bridge.StartReading();
        using var cts = new CancellationTokenSource();

        var send = bridge.SendNotificationAsync("process.write", ct: cts.Token);
        await wire.Started.Task.WaitAsync(TestTimeouts.Hang);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(TestTimeouts.Hang));
        Assert.False(disconnected.Task.IsCompleted, "the caller's cancel is not the write's deadline");

        clock.Advance(bridge.RequestTimeout + TimeSpan.FromSeconds(1));

        await disconnected.Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(bridge.IsClosed);
        Assert.Empty(wire.Methods);
    }

    /// <summary>
    /// The owner's handler runs with the write lock free: one that sends on the dying bridge is refused, rather than waiting
    /// for a lock the thread raising the event holds.
    /// </summary>
    [Fact]
    public async Task TheDisconnectHandler_IsNotRunUnderTheWriteLock()
    {
        var wire = new TearingWire();
        using var bridge = new SessionBridge(_ => new TaskCompletionSource<string?>().Task, wire.WriteLine, "test",
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        var fromHandler = new TaskCompletionSource<(Task Send, bool AtOnce)>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Disconnected += (_, _) =>
        {
            var late = bridge.SendNotificationAsync("late");
            fromHandler.TrySetResult((late, late.IsCompleted));
        };
        bridge.StartReading();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.SendNotificationAsync("first").WaitAsync(TestTimeouts.Hang));

        var (send, atOnce) = await fromHandler.Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(atOnce, "the handler's send waited for the write lock");
        await Assert.ThrowsAsync<IOException>(() => send.WaitAsync(TestTimeouts.Hang));
    }
}
