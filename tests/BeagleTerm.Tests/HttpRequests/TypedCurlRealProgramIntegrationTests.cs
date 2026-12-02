using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// End to end through <c>sm.exec</c> in bash mode (the input bar's default): a typed <c>curl</c> is
/// the real curl. The request reaches a local listener with curl's own User-Agent, curl's text is
/// the output, and no <c>httpRequest</c> object is reported. Before this was reverted, the daemon
/// sent the request itself (User-Agent: BeagleTerm's) and reported the panel object instead.
/// Integration category: run with <c>tman testf "FullyQualifiedName~TypedCurlRealProgram"</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class TypedCurlRealProgramIntegrationTests
{
    [Fact]
    public async Task TypedCurl_InBashMode_RunsCurl()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var userAgent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _ = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(stop.Token);
            await using var stream = socket.GetStream();
            var head = new StringBuilder();
            var buffer = new byte[4096];
            while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(buffer, stop.Token);
                if (n == 0) break;
                head.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }
            var ua = head.ToString().Split("\r\n").FirstOrDefault(l => l.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase));
            userAgent.TrySetResult(ua?["User-Agent:".Length..].Trim() ?? "");
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 13\r\nConnection: close\r\n\r\nreal-curl-ran"), stop.Token);
        }, stop.Token);

        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var serverScope = server;

        var complete = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var methods = new ConcurrentQueue<string>();
        var text = new StringBuilder();
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            methods.Enqueue(e.Method + " " + e.Params?.GetRawText());
            if (e.Method == "sm.output" && e.Params is { } p && p.TryGetProperty("output", out var o))
                lock (text) text.Append(o.ToString());
            if (e.Method == "sm.complete") complete.TrySetResult(0);
        }
        bridge.NotificationReceived += OnNotification;
        try
        {
            var resp = await bridge.SendRequestAsync("sm.exec", new { command = $"curl -s http://127.0.0.1:{port}/probe", bashMode = true });
            Assert.False(resp.IsError, resp.Error?.Message);

            var ua = await userAgent.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.StartsWith("curl/", ua);
            await complete.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.DoesNotContain(methods, m => m.Contains("httpRequest", StringComparison.Ordinal));
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
            await stop.CancelAsync();
        }
    }
}
