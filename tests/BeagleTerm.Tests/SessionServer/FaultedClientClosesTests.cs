using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A client the daemon has given up on is told so at once: its end of the connection closes, so whatever it is waiting
/// for fails now, as a closed connection, instead of timing out in silence.
///
/// <para>
/// A stream-backed client (the in-process transport the daemon wire tests speak) used to be faulted by disposing only
/// the daemon's READER. That ends the connection only where disposing a reader ends its pending read. On Windows an
/// anonymous pipe is synchronous and its pending read holds the handle open, so the read loop stayed parked, nothing
/// disposed the writer, and the peer saw neither another frame nor an end: a faulted window on a Windows CI runner
/// waited out 2 minutes for a <c>process.spawn</c> reply that would never come (2026-12-21). A socket client is shut
/// down both ways, which the peer reads as an end at once; that is pinned here too.
/// </para>
/// </summary>
public sealed class FaultedClientClosesTests
{
    /// <summary>"At once" with room for a loaded runner; the silence this replaces was 2 minutes.</summary>
    private static readonly TimeSpan AtOnce = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AFaultedStreamClient_WhosePendingReadOutlivesItsDisposal_IsReadAsAnEnd_AtOnce()
    {
        var toPeer = new Pipe();
        using var input = new ReadThatDisposeDoesNotEnd();
        var client = new ServerClient(new StreamReader(input), new StreamWriter(toPeer.Writer.AsStream()) { AutoFlush = true });
        var reading = client.ReadLineAsync();
        await input.ReadStarted.WaitAsync(TestTimeouts.Hang);

        await client.WriteLineAsync("{\"n\":1}", CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        using var peer = new StreamReader(toPeer.Reader.AsStream());
        Assert.Equal("{\"n\":1}", await peer.ReadLineAsync().WaitAsync(TestTimeouts.Hang));

        client.Supersede();

        Assert.Null(await peer.ReadLineAsync().WaitAsync(AtOnce));
        Assert.True(client.IsFaulted);

        input.EndRead();
        Assert.Null(await reading.WaitAsync(TestTimeouts.Hang));
        await client.DisposeAsync();
    }

    [Fact]
    public async Task AFaultedSocketClient_IsReadAsAnEnd_AtOnce()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint).WaitAsync(TestTimeouts.Hang);
        var accepted = await listener.AcceptSocketAsync().WaitAsync(TestTimeouts.Hang);
        await using var client = new ServerClient(accepted);

        await client.WriteLineAsync("{\"n\":1}", CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        using var reader = new StreamReader(new NetworkStream(peer, ownsSocket: false));
        Assert.Equal("{\"n\":1}", await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang));

        client.Supersede();

        Assert.Null(await reader.ReadLineAsync().WaitAsync(AtOnce));
        Assert.True(client.IsFaulted);
    }

    /// <summary>
    /// The daemon's input as a synchronous Windows pipe has it: a pending read is not ended by disposing the stream (its
    /// I/O holds the handle), only by the peer. <see cref="EndRead"/> is the peer closing.
    /// </summary>
    private sealed class ReadThatDisposeDoesNotEnd : Stream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadStarted => _started.Task;
        public void EndRead() => _end.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _end.Task.ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
