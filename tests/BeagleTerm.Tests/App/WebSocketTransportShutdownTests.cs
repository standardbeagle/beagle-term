using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

public class WebSocketTransportShutdownTests
{
    [Fact]
    public async Task CloseBounded_PeerThatNeverAnswersClose_IsAbortedAfterDeadline()
    {
        using var socket = new HangingCloseWebSocket();

        await WebSocketTransport.CloseBoundedAsync(socket, TimeSpan.FromMilliseconds(50))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    /// <summary>
    /// Stop releases the port, and on Linux the Close in Dispose binds it again to remove prefixes
    /// Stop already removed. Something that takes the freed port in between must not make Dispose
    /// throw (the gate saw "Address already in use" from SlowHttpRequest_DoesNotBlockLaterRequests).
    /// </summary>
    [Fact]
    public async Task Dispose_AfterStop_WhileThePortIsTakenByAnother_DoesNotThrow()
    {
        var (transport, port) = await StartOnFreePortAsync((_, _) => Task.FromResult(false));
        await transport.StopAsync().WaitAsync(TimeSpan.FromSeconds(20));
        using var squatter = new TcpListener(IPAddress.Loopback, port);
        try { squatter.Start(); }
        catch (SocketException) { /* still held by the listener on this platform: nothing to race */ }

        var thrown = Record.Exception(transport.Dispose);

        Assert.Null(thrown);
    }

    [Fact]
    public async Task SlowHttpRequest_DoesNotBlockLaterRequests()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<HttpListenerContext, CancellationToken, Task<bool>> handler = async (ctx, ct) =>
        {
            if (ctx.Request.Url!.AbsolutePath != "/slow") return false;
            await release.Task.WaitAsync(ct);
            ctx.Response.StatusCode = 200;
            ctx.Response.Close();
            return true;
        };
        var (transport, port) = await StartOnFreePortAsync(handler);
        using var started = transport;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var slow = http.GetAsync($"http://127.0.0.1:{port}/slow");
        using var fast = await http.GetAsync($"http://127.0.0.1:{port}/fast").WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(HttpStatusCode.OK, fast.StatusCode);
        Assert.False(slow.IsCompleted);

        release.SetResult();
        using var slowResponse = await slow.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(HttpStatusCode.OK, slowResponse.StatusCode);
    }

    /// <summary>
    /// A client disposed while its writer is wedged inside a send that ignores cancellation must
    /// not have its token source disposed under that writer: the writer goes on to link a new
    /// timeout source from it for the next queued message.
    /// </summary>
    [Fact]
    public async Task ClientDispose_WhileTheWriterIsWedged_LeavesTheWriterToFinishCleanly()
    {
        var socket = new WedgedSendWebSocket();
        var state = new WebSocketTransport.ClientState(socket, CancellationToken.None,
            writerJoinTimeout: TimeSpan.FromMilliseconds(50));
        Assert.True(state.TryEnqueue("first"));
        Assert.True(state.TryEnqueue("second"));
        await socket.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        state.Dispose();
        Assert.False(state.WriterTask.IsCompleted);
        socket.Release.SetResult();

        // Faulted would throw here.
        await state.WriterTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// The message cap alone let a wedged client hold 2048 frames of any size. A byte budget
    /// refuses once the backlog reaches it (and Send then reaps the client), while one large frame
    /// behind a short backlog is still taken.
    /// </summary>
    [Fact]
    public async Task AByteBudget_RefusesOnceTheBacklogReachesIt_ButTakesOneLargeFrame()
    {
        var socket = new WedgedSendWebSocket();
        var state = new WebSocketTransport.ClientState(socket, CancellationToken.None,
            writerJoinTimeout: TimeSpan.FromMilliseconds(50), maxOutboundBytes: 100);
        Assert.True(state.TryEnqueue("first"));
        await socket.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(state.TryEnqueue(new string('a', 40)));
        Assert.True(state.TryEnqueue(new string('b', 500)));
        Assert.Equal(540, state.QueuedBytes);
        Assert.False(state.TryEnqueue("c"));
        Assert.Equal(540, state.QueuedBytes);

        state.Dispose();
        socket.Release.SetResult();
        await state.WriterTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>The first send blocks — ignoring its token — until released; later ones succeed.</summary>
    private sealed class WedgedSendWebSocket : WebSocket
    {
        public TaskCompletionSource SendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => Task.CompletedTask;
        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            if (SendEntered.TrySetResult())
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>
    /// HttpListener cannot bind port 0, so a free port is probed and then bound — and anything
    /// else in the machine can take it in between (parallel gates share build hosts). Retry on
    /// a fresh port when the bind loses that race instead of failing the test on it.
    /// </summary>
    private static async Task<(WebSocketTransport Transport, int Port)> StartOnFreePortAsync(
        Func<HttpListenerContext, CancellationToken, Task<bool>> handler)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = FreePort();
            var transport = new WebSocketTransport(port) { HttpRequestHandler = handler };
            try
            {
                await transport.StartAsync();
                return (transport, port);
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                transport.Dispose();
            }
        }
    }

    private sealed class HangingCloseWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }
        public override async Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            => CloseAsync(status, description, ct);
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
            => throw new NotSupportedException();
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
