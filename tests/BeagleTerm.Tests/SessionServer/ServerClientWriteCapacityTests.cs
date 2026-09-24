using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

public class ServerClientWriteCapacityTests
{
    [Fact]
    public async Task FileTreeDisconnectReleasesDispatchButKeepsNativeCapacity()
    {
        using var nativeSlots = new SemaphoreSlim(1, 1);
        using var handler = new BeagleTerm.SessionServer.Capabilities.FileTreeRpcHandler(
            nativeSlots, TimeSpan.FromSeconds(30));
        using var writer = new StreamWriter(new MemoryStream());
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        using var ct = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = handler.OffloadAndRespond(client, 1, ct.Token, _ =>
        {
            started.SetResult();
            release.Wait();
            return new { found = false };
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ct.CancelAsync();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, nativeSlots.CurrentCount);
            Assert.False(handler.WaitForInFlightAsync().IsCompleted);
        }
        finally
        {
            release.Set();
            await handler.WaitForInFlightAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, nativeSlots.CurrentCount);
    }

    [Fact]
    public async Task ResponsesSerializeOnlyAfterTheWriterIsAvailable()
    {
        using var writer = new BlockedWriter();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        var first = client.WriteLineAsync("first", CancellationToken.None);
        var result = new CountedResult();
        var second = client.WriteResponseAsync(1, result);
        Assert.Equal(0, result.Reads);
        writer.Release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, result.Reads);
    }

    [Fact]
    public async Task ABurstOfNotificationsBehindASlowWriteDoesNotFaultTheClient()
    {
        // Notifications are fire-and-forget single writes: one sm.output per line, a filetree
        // flush of up to 256 events, a stream of agent deltas. A cap of 64 queued writes dropped
        // healthy clients the moment one write was slow and a burst queued up behind it.
        using var writer = new BlockedWriter();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        var writes = Enumerable.Range(0, 1000)
            .Select(i => client.WriteLineAsync($"{{\"n\":{i}}}", CancellationToken.None)).ToArray();

        Assert.False(client.IsFaulted, "a burst behind one slow write must not drop the client");

        writer.Release.SetResult();
        // A hang guard, not a speed assertion: 1000 queued writes drain one lock hand-off at a
        // time on thread-pool continuations, and under the parallel gate on a loaded machine that
        // measured right at 10s once while taking <1s alone.
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(client.IsFaulted);
        Assert.Equal(1000, writer.Written);
    }

    [Fact]
    public async Task ExceedingTheCharBudgetStillFaultsWithoutSerializingResponses()
    {
        // Memory stays bounded: the char budget, not a write count, is what drops a client whose
        // backlog is genuinely unbounded.
        using var writer = new BlockedWriter();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer)
        {
            PendingWriteCharBudget = 100,
        };
        var first = client.WriteLineAsync(new string('a', 60), CancellationToken.None);
        Assert.False(client.IsFaulted);

        var over = client.WriteLineAsync(new string('b', 60), CancellationToken.None);
        var result = new CountedResult();
        await client.WriteResponseAsync(1, result);

        Assert.True(client.IsFaulted);
        Assert.Equal(0, result.Reads);
        writer.Release.SetResult();
        await Task.WhenAll(first, over).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class CountedResult
    {
        internal int Reads;
        public string Value { get { Reads++; return "value"; } }
    }

    private sealed class BlockedWriter() : StreamWriter(new MemoryStream())
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _written;
        internal int Written => Volatile.Read(ref _written);
        public override async Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            await Release.Task.WaitAsync(cancellationToken);
            Interlocked.Increment(ref _written);
        }
    }
}
