using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A session whose output the daemon emits BEFORE the <c>session.create</c> reply reaches the
/// client. The daemon starts reading the PTY before it writes the reply (so a client drop cannot
/// leak the read loop), so a fast process like <c>pwd</c> can have its output enqueued on the
/// connection ahead of the reply that names the session.
///
/// <para>The transport subscribes to the shared bridge before it sends the request and filters
/// notifications by <c>_sessionId</c>, which is only assigned once the reply lands. Any output
/// that arrives in that gap used to be dropped — the reader saw nothing, EOF'd when the process
/// exited, and the terminal came up empty. This is the WSL <c>pwd</c> case: htop always wins the
/// race because it is slow to render, so only a fast-exiting command ever lost its output.</para>
/// </summary>
public class WorkspacePtyTransportEarlyOutputTests
{
    private static readonly TransportConfig AnyConfig =
        new WorkspaceTransportConfig { Hostname = "test", Username = "u", Port = 22 };

    private const string SessionId = "s1";

    private sealed class EarlyOutputBridge : ISessionBridge
    {
        public string Host => "fake";

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            if (method == "session.create")
            {
                // The daemon's ordering: output is enqueued before the reply that names the
                // session. Raised synchronously so the race is deterministic, not scheduling luck.
                using var doc = JsonDocument.Parse(
                    $"{{\"sessionId\":\"{SessionId}\",\"data\":\"L2hvbWUvdQo=\"}}");
                NotificationReceived?.Invoke(this,
                    new WorkspaceNotificationEventArgs("output", doc.RootElement.Clone()));
            }

            using var reply = JsonDocument.Parse($"{{\"sessionId\":\"{SessionId}\",\"pid\":5}}");
            return Task.FromResult(new JsonRpcResponse(1L, reply.RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose()
        {
            _ = NotificationReceived;
            _ = Disconnected;
        }
    }

    private sealed class FakeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        public void Touch()
        {
            BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs("k", bridge));
            BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs("k", new Exception()));
        }
    }

    private static async Task<(WorkspacePtyTransport transport, EarlyOutputBridge bridge)> StartAsync()
    {
        var bridge = new EarlyOutputBridge();
        var transport = new WorkspacePtyTransport(new FakeManager(bridge), AnyConfig, "workspace");
        await transport.StartAsync(new TransportStartOptions { Command = "pwd", Cols = 80, Rows = 24 });
        return (transport, bridge);
    }

    [Fact]
    public async Task OutputEmittedBeforeTheCreateReply_IsNotLost()
    {
        var (transport, _) = await StartAsync();

        var buffer = new byte[256];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var read = await transport.ReaderStream.ReadAsync(buffer, cts.Token);
        var output = Encoding.UTF8.GetString(buffer, 0, read);
        transport.Dispose();

        Assert.Equal("/home/u\n", output);
    }
}
