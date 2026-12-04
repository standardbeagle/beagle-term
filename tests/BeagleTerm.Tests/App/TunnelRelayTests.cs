using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using BeagleTerm.App.Handlers;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

public class TunnelRelayTests
{
    private sealed class DuplexStream(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken ct) => write.FlushAsync(ct);
        public override int Read(byte[] b, int o, int c) => read.Read(b, o, c);
        public override ValueTask<int> ReadAsync(Memory<byte> m, CancellationToken ct = default) => read.ReadAsync(m, ct);
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => write.Write(b, o, c);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default) => write.WriteAsync(m, ct);
    }

    [Fact]
    public async Task ClientHalfClose_DoesNotCutTheResponse()
    {
        // client -> relay (localIn), relay -> client (localOut); relay <-> remote likewise.
        var localIn = new Pipe(); var localOut = new Pipe();
        var remoteIn = new Pipe(); var remoteOut = new Pipe();
        var local = new DuplexStream(localIn.Reader.AsStream(), localOut.Writer.AsStream());
        var remote = new DuplexStream(remoteIn.Reader.AsStream(), remoteOut.Writer.AsStream());

        var remoteWriteShutdown = new TaskCompletionSource();
        var relay = TunnelRelay.RunAsync(local, remote,
            shutdownLocalWrite: () => localOut.Writer.Complete(),
            shutdownRemoteWrite: () => { remoteOut.Writer.Complete(); remoteWriteShutdown.TrySetResult(); },
            CancellationToken.None);

        // Client uploads and half-closes.
        await localIn.Writer.WriteAsync("request"u8.ToArray());
        await localIn.Writer.CompleteAsync();

        // Remote sees the request and EOF, and only THEN answers.
        using var remoteReader = new StreamReader(remoteOut.Reader.AsStream());
        Assert.Equal("request", await remoteReader.ReadToEndAsync().WaitAsync(TestTimeouts.Hang));
        await remoteWriteShutdown.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(relay.IsCompleted, "relay must stay up for the response direction");

        await remoteIn.Writer.WriteAsync("response"u8.ToArray());
        await remoteIn.Writer.CompleteAsync();

        using var clientReader = new StreamReader(localOut.Reader.AsStream());
        Assert.Equal("response", await clientReader.ReadToEndAsync().WaitAsync(TestTimeouts.Hang));
        await relay.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public void Retarget_SetsSessionManagerIdWithoutMutatingOriginalShape()
    {
        var node = (JsonObject)PortForwardReplyRouting.Retarget(
            new { sessionManagerId = "first", remotePort = 8080 }, "second");

        Assert.Equal("second", (string?)node["sessionManagerId"]);
        Assert.Equal(8080, (int?)node["remotePort"]);
    }
}
