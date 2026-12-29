using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// forward:ensure — where this machine reaches a port of a session manager's host, asked before the
/// window opens a page a program on that host requested. A host that shares localhost answers with
/// the same port and no forward; an SSH host gets a forward, and asking again reuses it.
/// </summary>
public sealed class PortForwardEnsureTests : IDisposable
{
    private readonly SessionStore _store = TempStore.Create();

    public void Dispose() => _store.Dispose();

    private sealed class Transport : IMessageTransport
    {
        public ConcurrentQueue<JsonElement> Sent { get; } = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => Sent.Enqueue(JsonDocument.Parse(message).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private (PortForwardMessageHandler Handler, Dictionary<string, Func<JsonElement, Task>> Routes, Transport Transport) Rig(
        SessionTransportRegistry registry, WorkspaceConnectionManager manager)
    {
        var transport = new Transport();
        var handler = new PortForwardMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            registry, manager, new SessionStoreForwardPolicyStore(_store));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, fn) => routes[t] = fn);
        return (handler, routes, transport);
    }

    private static async Task<JsonElement> EnsureAsync(Dictionary<string, Func<JsonElement, Task>> routes, Transport transport,
        object payload)
    {
        transport.Sent.Clear();
        await routes["forward:ensure"](JsonSerializer.SerializeToElement(payload));
        return transport.Sent.Single(m => m.GetProperty("type").GetString()!.StartsWith("forward:ensure"));
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task AHostSharingLocalhost_AnswersWithTheSamePort_AndNoForward()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", new WslTransportConfig { Distro = "Ubuntu" });
        var (handler, routes, transport) = Rig(registry, new WorkspaceConnectionManager());
        using var _ = handler;

        var reply = await EnsureAsync(routes, transport, new { sessionManagerId = "sm-wsl", remotePort = 5173, correlationId = "c-1" });

        Assert.Equal("forward:ensure:result", reply.GetProperty("type").GetString());
        var p = reply.GetProperty("payload");
        Assert.Equal("c-1", p.GetProperty("correlationId").GetString());
        Assert.Equal(5173, p.GetProperty("localPort").GetInt32());
        Assert.False(p.GetProperty("forwarded").GetBoolean());
    }

    [Fact]
    public async Task NoSessionManager_IsThisMachine_SameAnswer()
    {
        var (handler, routes, transport) = Rig(new SessionTransportRegistry(), new WorkspaceConnectionManager());
        using var _ = handler;

        var reply = await EnsureAsync(routes, transport, new { remotePort = 3000, correlationId = "c-2" });

        Assert.Equal(3000, reply.GetProperty("payload").GetProperty("localPort").GetInt32());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public async Task APortOutOfRange_IsAnErrorReply(int port)
    {
        var (handler, routes, transport) = Rig(new SessionTransportRegistry(), new WorkspaceConnectionManager());
        using var _ = handler;

        var reply = await EnsureAsync(routes, transport, new { remotePort = port, correlationId = "c-3" });

        Assert.Equal("forward:ensure:error", reply.GetProperty("type").GetString());
        Assert.Equal("c-3", reply.GetProperty("payload").GetProperty("correlationId").GetString());
    }

    /// <summary>A host the window hears but has no session on: never answered as if its port were this computer's.</summary>
    [Theory]
    [InlineData("workspace://me@devbox:22", true)]
    [InlineData("workspace://me@devbox:22", false)]
    [InlineData("local", true)]
    public async Task AHostLink_SharesLocalhostOnlyWhenItsHostDoes(string uri, bool linked)
    {
        var registry = new SessionTransportRegistry();
        TransportConfig config = uri == "local" ? new LocalTransportConfig() : TransportConfig.Parse(uri)!;
        var id = "host:" + config.ConnectionKey;
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" });
        if (linked) registry.SetHostLink(new HostLink(id, config, connection, 1));
        var (handler, routes, transport) = Rig(registry, new WorkspaceConnectionManager());
        using var _ = handler;

        var reply = await EnsureAsync(routes, transport, new { sessionManagerId = id, remotePort = 5173, correlationId = "c-6" });

        Assert.Equal(uri == "local" ? "forward:ensure:result" : "forward:ensure:error", reply.GetProperty("type").GetString());
    }

    [Fact]
    public async Task AnSshHost_IsForwarded_AndAskingAgainReusesTheForward()
    {
        var registry = new SessionTransportRegistry();
        var hostConfig = new WorkspaceTransportConfig { Hostname = "devbox" };
        registry.Register("sm-ssh", hostConfig);
        var (handler, routes, transport) = Rig(registry, new WorkspaceConnectionManager());
        using var _ = handler;
        using var connection = new WorkspaceConnection(hostConfig);
        handler.StartServiceForTest("sm-ssh", SessionTransportRegistry.GetConnectionKey(hostConfig)!, connection);
        var remotePort = FreePort();

        var first = (await EnsureAsync(routes, transport, new { sessionManagerId = "sm-ssh", remotePort, correlationId = "c-4" }))
            .GetProperty("payload");
        Assert.True(first.GetProperty("forwarded").GetBoolean());
        var localPort = first.GetProperty("localPort").GetInt32();
        Assert.InRange(localPort, 1, 65535);

        var again = (await EnsureAsync(routes, transport, new { sessionManagerId = "sm-ssh", remotePort, correlationId = "c-5" }))
            .GetProperty("payload");
        Assert.Equal(localPort, again.GetProperty("localPort").GetInt32());
        Assert.Equal("c-5", again.GetProperty("correlationId").GetString());
    }
}
