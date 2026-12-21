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

        await Assert.ThrowsAnyAsync<Exception>(() => bridge.SendNotificationAsync("process.write", new { data = "first" }));

        // The next send must not follow half a frame onto the wire.
        await Assert.ThrowsAnyAsync<Exception>(() => bridge.SendNotificationAsync("process.write", new { data = "second" }));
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
            if (first) { first = false; await gate.Task; }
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
}
