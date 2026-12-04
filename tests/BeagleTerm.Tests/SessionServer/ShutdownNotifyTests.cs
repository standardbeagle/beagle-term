using System.Text;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>server.shutdown</c> tells every attached client it is going. It used to do that one client at
/// a time, awaited, and BEFORE saving state: a single wedged GUI held its write for the whole send
/// timeout, the stopper's grace ran out, and the daemon was killed without ever saving. The notice
/// now goes out after the save, to every client at once, each bounded.
/// </summary>
public sealed class ShutdownNotifyTests
{
    [Fact]
    public async Task AWedgedClient_DoesNotKeepTheOthersUninformed_OrHoldUpTheStop()
    {
        var wedged = new WedgedStream();
        var healthySink = new MemoryStream();
        await using var stuck = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(wedged, new UTF8Encoding(false)) { AutoFlush = true });
        await using var healthy = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(healthySink, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });

        // The wedged client comes FIRST, as it would have in the old sequential loop.
        await BeagleTerm.SessionServer.SessionServer.NotifyAllBoundedAsync(
                [stuck, healthy], """{"method":"server.shuttingDown"}""", TimeSpan.FromMilliseconds(200))
            .WaitAsync(TestTimeouts.Hang);

        Assert.True(wedged.WriteStarted, "the wedged client was never even tried");
        Assert.Contains("server.shuttingDown", Encoding.UTF8.GetString(healthySink.ToArray()));
        wedged.Release();
    }

    /// <summary>A peer that never drains: every write blocks until released or cancelled.</summary>
    private sealed class WedgedStream : Stream
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _started;

        public bool WriteStarted => _started;

        public void Release() => _release.TrySetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            _started = true;
            await _release.Task.WaitAsync(ct);
        }

        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) =>
            WriteAsync(b.AsMemory(o, c), ct).AsTask();

        public override void Write(byte[] b, int o, int c) => WriteAsync(b, o, c, CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();

        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin s) => 0;
        public override void SetLength(long v) { }
    }
}
