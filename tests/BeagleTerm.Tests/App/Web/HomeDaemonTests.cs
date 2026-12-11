using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host's home (DESIGN.md, "Pairing from another computer"): this computer's session server — the local one,
/// or on a server with no desktop the remote-mode one the user's window deployed — reached attach-only, kept
/// connected, and registered on every new connection.
/// </summary>
public sealed class HomeDaemonTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void Home_IsTheDeployedSessionServer_WhenOneServesHere_ElseTheLocalOne(bool local, bool coLocated, bool deployedIsHome) =>
        Assert.Equal(deployedIsHome ? HomeKind.CoLocated : HomeKind.Local, HomeDaemon.Choose(local, coLocated));

    private sealed class StubBridge(string host) : ISessionBridge
    {
        public string Host => host;
        public int Disposed;
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default) =>
            Task.FromResult(new JsonRpcResponse(1, JsonSerializer.SerializeToElement(new { }), null));
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("gone"));
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Fact]
    public async Task TheDeployedSessionServer_IsHome_RegisteredOnce_AndAgainAfterALoss()
    {
        var made = new List<StubBridge>();
        var localAsked = 0;
        await using var home = new HomeDaemon(
            _ => { localAsked++; return Task.FromResult<ISessionBridge>(new StubBridge("local")); },
            () => HomeKind.CoLocated,
            _ => { var b = new StubBridge("deployed"); made.Add(b); return Task.FromResult<ISessionBridge>(b); });
        var registered = new List<ISessionBridge>();
        home.Connected = (b, _) => { registered.Add(b); return Task.CompletedTask; };

        var first = await home.GetAsync(CancellationToken.None);
        Assert.Same(first, await home.GetAsync(CancellationToken.None));
        Assert.Equal(HomeKind.CoLocated, home.Kind);
        Assert.Equal(0, localAsked);
        Assert.Equal([first], registered);

        // A lost connection is the web host's to close (it opened it), and the next use connects and registers again.
        made[0].Drop();
        Assert.Equal(1, made[0].Disposed);
        var second = await home.GetAsync(CancellationToken.None);
        Assert.NotSame(first, second);
        Assert.Equal([first, second], registered);
    }

    [Fact]
    public async Task TheLocalSessionServer_IsHome_AndItsBridge_IsTheRoutersToClose()
    {
        var local = new StubBridge("local");
        await using var home = new HomeDaemon(_ => Task.FromResult<ISessionBridge>(local), () => HomeKind.Local,
            _ => throw new InvalidOperationException("not asked"));
        Assert.Same(local, await home.GetAsync(CancellationToken.None));
        local.Drop();
        Assert.Equal(0, local.Disposed);
    }

    [Fact]
    public async Task RunAsync_KeepsHomeConnected_AndRetriesWhenThereIsNone()
    {
        var attempts = 0;
        var connected = new TaskCompletionSource<ISessionBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var home = new HomeDaemon(_ => throw new IOException("unused"), () => HomeKind.CoLocated, _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new SocketException((int)SocketError.ConnectionRefused);
            return Task.FromResult<ISessionBridge>(new StubBridge("deployed"));
        });
        home.Connected = (b, _) => { connected.TrySetResult(b); return Task.CompletedTask; };
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var stop = new CancellationTokenSource();
        var loop = home.RunAsync(stop.Token, time);

        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (!connected.Task.IsCompleted && DateTime.UtcNow < until)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(10);
        }
        await connected.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, attempts);
        stop.Cancel();
        await loop.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public void TheOrigin_IsTheConfiguredNameOverHttps_ElseLoopback()
    {
        Assert.Equal("https://box.tailnet.ts.net:8443", WebHostRegistration.OriginFor(["box.tailnet.ts.net:8443"], 5290));
        Assert.Equal("http://127.0.0.1:5290", WebHostRegistration.OriginFor([], 5290));
    }

    [Fact]
    public async Task TheDeployedSessionServer_IsReachedWithItsKey_AndARefusedKeyIsNoHome()
    {
        if (!Socket.OSSupportsUnixDomainSockets) return;
        var dir = Path.Combine(Path.GetTempPath(), "bt-home-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var socketPath = Path.Combine(dir, "s.sock");
        try
        {
            await File.WriteAllTextAsync(socketPath + ".key", "right-key\n");
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(4);
            var seen = new List<string>();
            var serve = Task.Run(async () =>
            {
                for (var n = 0; n < 2; n++)
                {
                    using var conn = await listener.AcceptAsync();
                    await using var stream = new NetworkStream(conn);
                    using var reader = new StreamReader(stream);
                    await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    var line = await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
                    var request = JsonRpcProtocol.TryParseRequest(line!)!;
                    lock (seen) seen.Add(request.Method);
                    var ok = request.GetStringParam("key") == "right-key";
                    await writer.WriteLineAsync(ok
                        ? JsonRpcProtocol.SerializeResponse(request.Id, new { authenticated = true })
                        : JsonRpcProtocol.SerializeErrorResponse(request.Id, JsonRpcProtocol.InvalidParams, "bad key"));
                    // Hold the connection until the client is done with it.
                    try { await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang); } catch (Exception) { }
                }
            });

            using (var bridge = await CoLocatedDaemon.ConnectAsync(socketPath, CancellationToken.None).WaitAsync(TestTimeouts.Hang))
                Assert.NotNull(bridge);

            await File.WriteAllTextAsync(socketPath + ".key", "wrong-key\n");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                CoLocatedDaemon.ConnectAsync(socketPath, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
            await serve.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(["auth", "auth"], seen);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
