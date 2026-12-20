using System.Net.Sockets;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The <c>--attach</c> relay against a daemon that closes the connection at each point before it is
/// attached, as one that is stopping or being replaced does. It died there with an unhandled
/// "Broken pipe" and a core dump; it is a failed attach: the reason on stderr, exit code 1.
/// </summary>
public sealed class StdioBridgeAttachTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-at-").FullName;
    private readonly string _socketPath;
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    public StdioBridgeAttachTests()
    {
        _socketPath = Path.Combine(_dir, "s.sock");
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(4);
    }

    public void Dispose()
    {
        _listener.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private async Task<(int ExitCode, string Stderr, string Stdout)> AttachAsync(
        Func<Socket, Task> daemon, string key = "k", CancellationToken ct = default)
    {
        await File.WriteAllTextAsync(_socketPath + ".key", key);
        using var stderr = new StringWriter();
        using var stdout = new MemoryStream();
        var serving = ServeOneAsync(daemon);
        var exitCode = await StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => stdout, stderr, ct)
            .WaitAsync(TestTimeouts.Hang);
        await serving.WaitAsync(TestTimeouts.Hang);
        return (exitCode, stderr.ToString(), Encoding.UTF8.GetString(stdout.ToArray()));
    }

    private async Task ServeOneAsync(Func<Socket, Task> daemon)
    {
        using var client = await _listener.AcceptAsync();
        await daemon(client);
    }

    private static async Task ReadRequestAsync(Socket client)
    {
        var one = new byte[1];
        while (await client.ReceiveAsync(one) == 1 && one[0] != (byte)'\n') { }
    }

    [Fact]
    public async Task ClosedBeforeTheRequest_IsAFailedAttach()
    {
        // More than a socket buffer holds, so the write is still going when the daemon closes.
        await File.WriteAllTextAsync(_socketPath + ".key", new string('k', 4 * 1024 * 1024));
        using var stderr = new StringWriter();
        var attach = StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => new MemoryStream(), stderr, default);
        (await _listener.AcceptAsync().WaitAsync(TestTimeouts.Hang)).Dispose();

        Assert.Equal(1, await attach.WaitAsync(TestTimeouts.Hang));
        Assert.StartsWith("The daemon closed the connection during authentication", stderr.ToString());
    }

    [Fact]
    public async Task ClosedPartWayThroughTheRequest_IsAFailedAttach()
    {
        var (exitCode, stderr, _) = await AttachAsync(async client =>
        {
            Assert.True(await client.ReceiveAsync(new byte[1024]) > 0); // some of it; the rest is unread at the close
        }, key: new string('k', 4 * 1024 * 1024));

        Assert.Equal(1, exitCode);
        Assert.StartsWith("The daemon closed the connection during authentication", stderr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,")]
    public async Task ClosedAfterTheRequest_BeforeAWholeReply_IsAFailedAttach(string partialReply)
    {
        var (exitCode, stderr, stdout) = await AttachAsync(async client =>
        {
            await ReadRequestAsync(client);
            if (partialReply.Length > 0) await client.SendAsync(Encoding.UTF8.GetBytes(partialReply));
        });

        Assert.Equal(1, exitCode);
        Assert.StartsWith("The daemon closed the connection during authentication", stderr);
        Assert.Empty(stdout); // nothing of it may reach the JSON-RPC channel
    }

    [Fact]
    public async Task ARefusedKey_SaysSo()
    {
        var (exitCode, stderr, _) = await AttachAsync(async client =>
        {
            await ReadRequestAsync(client);
            await client.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32001,\"message\":\"no\"}}\n"u8.ToArray());
        });

        Assert.Equal(1, exitCode);
        Assert.Equal("Authentication with daemon failed", stderr.Trim());
    }

    [Fact]
    public async Task ClosedAfterTheReply_EndsAnAttachThatWorked()
    {
        var (exitCode, stderr, stdout) = await AttachAsync(async client =>
        {
            await ReadRequestAsync(client);
            await client.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\nhello\n"u8.ToArray());
        });

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr);
        Assert.Equal("hello\n", stdout);
    }

    /// <summary>A stdin nobody types into: it ends only when the relay cancels the read.</summary>
    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
