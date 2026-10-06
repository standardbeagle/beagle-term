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

    [Fact]
    public async Task SlowHttpRequest_DoesNotBlockLaterRequests()
    {
        var port = FreePort();
        using var transport = new WebSocketTransport(port);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.HttpRequestHandler = async (ctx, ct) =>
        {
            if (ctx.Request.Url!.AbsolutePath != "/slow") return false;
            await release.Task.WaitAsync(ct);
            ctx.Response.StatusCode = 200;
            ctx.Response.Close();
            return true;
        };
        await transport.StartAsync();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var slow = http.GetAsync($"http://127.0.0.1:{port}/slow");
        using var fast = await http.GetAsync($"http://127.0.0.1:{port}/fast").WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(HttpStatusCode.OK, fast.StatusCode);
        Assert.False(slow.IsCompleted);

        release.SetResult();
        using var slowResponse = await slow.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(HttpStatusCode.OK, slowResponse.StatusCode);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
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
