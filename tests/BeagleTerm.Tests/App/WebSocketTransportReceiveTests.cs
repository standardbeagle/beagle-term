using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

public class WebSocketTransportReceiveTests
{
    [Fact]
    public async Task ReceiveMessages_PreservesUtf8AcrossEveryByteBoundary_AndResetsBetweenMessages()
    {
        const string text = "{\"text\":\"\u00e9\u4e2d\ud83d\ude80\"}";
        var bytes = Encoding.UTF8.GetBytes(text);
        var frames = bytes.Select((b, i) => (new[] { b }, i == bytes.Length - 1));
        using var socket = new ScriptedWebSocket(frames.Concat(frames));
        using var transport = new WebSocketTransport();
        var messages = new List<string>();
        transport.MessageReceived += messages.Add;

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None);

        Assert.Equal(new[] { text, text }, messages);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiveMessages_OversizeMessage_AbortsWithoutDispatch(bool finalFrame)
    {
        using var socket = new ScriptedWebSocket(Frames(WebSocketTransport.MaxIncomingMessageBytes + 1, finalFrame));
        using var transport = new WebSocketTransport();
        var messages = new List<string>();
        transport.MessageReceived += messages.Add;

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None);

        Assert.Empty(messages);
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    [Fact]
    public async Task ReceiveMessages_AllowsFiftyMiBBase64Json()
    {
        var base64Length = 4 * ((50 * 1024 * 1024 + 2) / 3);
        var frames = new[] { (Encoding.UTF8.GetBytes("{\"content\":\""), false) }
            .Concat(Frames(base64Length, false))
            .Append((Encoding.UTF8.GetBytes("\"}"), true));
        using var socket = new ScriptedWebSocket(frames);
        using var transport = new WebSocketTransport();
        var receivedLength = 0;
        transport.MessageReceived += message => receivedLength = message.Length;

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None);

        Assert.Equal(base64Length + 14, receivedLength);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Theory]
    [InlineData(new byte[] { 0xc3 })]
    [InlineData(new byte[] { 0xc3, 0x28 })]
    public async Task ReceiveMessages_InvalidOrTruncatedUtf8_AbortsWithoutDispatch(byte[] bytes)
    {
        using var socket = new ScriptedWebSocket([(bytes, true)]);
        using var transport = new WebSocketTransport();
        var messages = new List<string>();
        transport.MessageReceived += messages.Add;

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None);

        Assert.Empty(messages);
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    [Fact]
    public async Task ReceiveMessages_IncompleteMessageSilence_AbortsWithoutDispatch()
    {
        using var socket = new ScriptedWebSocket([(new byte[] { 0xc3 }, false)], stall: true);
        using var transport = new WebSocketTransport();
        var messages = new List<string>();
        transport.MessageReceived += messages.Add;

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None,
            silenceTimeout: TimeSpan.FromMilliseconds(20)).WaitAsync(TestTimeouts.Hang);

        Assert.Empty(messages);
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    [Fact]
    public async Task ReceiveMessages_ExactCap_IsAcceptedAndBudgetResets()
    {
        using var socket = new ScriptedWebSocket([(new byte[] { 65, 66 }, true), (new byte[] { 67, 68 }, true)]);
        using var transport = new WebSocketTransport();
        var messages = new List<string>();
        transport.MessageReceived += messages.Add;

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None, maxMessageBytes: 2);

        Assert.Equal(new[] { "AB", "CD" }, messages);
    }

    // Every test in this class constructs a transport on the default port (5280) and never
    // starts it. Disposing one used to bind that port on Linux (HttpListener.Close walks its
    // prefixes through HttpEndPointManager, which binds each endpoint to remove it), so these
    // tests threw "Address already in use" from Dispose whenever another process held 5280 —
    // a dev backend, or another checkout's gate. An unstarted transport must touch no port.
    [Fact]
    public void Dispose_NeverStarted_BindsNothing_EvenWhenThePortIsTaken()
    {
        var occupant = new TcpListener(IPAddress.Loopback, 0);
        occupant.Start();
        try
        {
            var port = ((IPEndPoint)occupant.LocalEndpoint).Port;
            var transport = new WebSocketTransport(port);

            var thrown = Record.Exception(transport.Dispose);

            Assert.Null(thrown);
        }
        finally
        {
            occupant.Stop();
        }
    }

    private static IEnumerable<(byte[] Bytes, bool End)> Frames(int length, bool finalFrame)
    {
        var block = Enumerable.Repeat((byte)'A', 4096).ToArray();
        while (length > 0)
        {
            var count = Math.Min(length, block.Length);
            length -= count;
            yield return (count == block.Length ? block : block[..count], length == 0 && finalFrame);
        }
    }

    // Only the socket boundary is simulated; all assembly, decoding, deadlines and rejection
    // run through the same receive loop used by accepted HttpListener connections.
    [Fact]
    public async Task ReceiveMessages_CloseWhileTheWriterIsSending_AbortsInsteadOfThrowing()
    {
        // The peer closed while the writer task had a SendAsync outstanding. WebSocket allows one
        // outstanding send, and a close frame is a send: CloseOutputAsync threw
        // InvalidOperationException, which escaped this fire-and-forget loop and surfaced as an
        // unobserved task exception (two crash reports in one E2E run).
        using var socket = new ScriptedWebSocket([], sendInFlight: true);
        using var transport = new WebSocketTransport();

        await transport.ReceiveMessagesAsync(socket, CancellationToken.None);

        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    private sealed class ScriptedWebSocket(
        IEnumerable<(byte[] Bytes, bool End)> frames, bool stall = false, bool sendInFlight = false) : WebSocket
    {
        private readonly IEnumerator<(byte[] Bytes, bool End)> _frames = frames.GetEnumerator();
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => _frames.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => CloseOutputAsync(status, description, ct);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
        {
            if (sendInFlight)
                throw new InvalidOperationException("There is already one outstanding 'SendAsync' call for this WebSocket instance.");
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
            => throw new NotSupportedException();
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_frames.MoveNext())
            {
                var (bytes, end) = _frames.Current;
                bytes.AsSpan().CopyTo(buffer.AsSpan());
                return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, end);
            }
            if (stall) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }
    }
}
