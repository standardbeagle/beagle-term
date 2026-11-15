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
    public async Task ExceedingTheByteBudgetStillFaultsWithoutSerializingResponses()
    {
        // Memory stays bounded: the byte budget, not a write count, is what drops a client whose
        // backlog is genuinely unbounded. A queued string line retains two bytes a char.
        using var writer = new BlockedWriter();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer)
        {
            PendingWriteByteBudget = 200,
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

    [Fact]
    public async Task Utf8Frames_AreOrderedWithStringLines_OnOneStream()
    {
        var stream = new MemoryStream();
        // Not auto-flushing on purpose: a raw frame must not overtake a line still in the writer.
        var writer = new StreamWriter(stream) { NewLine = "\n" };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        await client.WriteLineAsync("{\"n\":1}", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await client.WriteUtf8Async("{\"n\":2}\n"u8.ToArray(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await client.WriteLineAsync("{\"n\":3}", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await writer.FlushAsync();

        Assert.False(client.IsFaulted);
        Assert.Equal("{\"n\":1}\n{\"n\":2}\n{\"n\":3}\n", System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task Utf8Frames_CountAgainstTheSameByteBudget()
    {
        using var writer = new BlockedWriter();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer)
        {
            PendingWriteByteBudget = 200,
        };
        var first = client.WriteLineAsync(new string('a', 60), CancellationToken.None); // 120 bytes
        Assert.False(client.IsFaulted);

        var over = client.WriteUtf8Async(new byte[100], CancellationToken.None); // 220 > 200
        Assert.True(client.IsFaulted);

        writer.Release.SetResult();
        await Task.WhenAll(first, over).WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A frame that has started is written whole: the caller's token governs the wait for the
    /// lock, never the write — cutting it would leave half a JSON line on an open connection.
    /// </summary>
    [Fact]
    public async Task Utf8Frame_InFlight_IsNotCutByTheCallersToken()
    {
        var stream = new GatedStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(stream) { AutoFlush = true });
        using var cts = new CancellationTokenSource();

        var write = client.WriteUtf8Async("{\"whole\":true}\n"u8.ToArray(), cts.Token);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        stream.Gate.SetResult();
        await write.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(client.IsFaulted);
        Assert.Equal("{\"whole\":true}\n", System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task Utf8Frame_WaitingForTheLock_IsCancelledByTheCallersToken()
    {
        using var writer = new BlockedWriter();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        var holder = client.WriteLineAsync("holds the lock", CancellationToken.None);
        using var cts = new CancellationTokenSource();

        var queued = client.WriteUtf8Async(new byte[10], cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(client.IsFaulted);

        writer.Release.SetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class GatedStream : MemoryStream
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Gate.Task.WaitAsync(cancellationToken);
            Write(buffer.Span);
        }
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
