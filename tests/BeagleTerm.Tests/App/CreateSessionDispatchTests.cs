using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>createSession</c> held the transport read thread for 10.4s in an installed build
/// ("slow dispatch: createSession held the read thread 10453ms"). Its only await —
/// <c>TryInitializeLocalBridgeAsync</c> — completes synchronously once the local bridge is up, so
/// everything after it ran on the caller's thread: constructing the in-process companion
/// <see cref="Session"/>, which builds a whole <c>PowerShellHost</c> (seconds cold), and resolving
/// the session PATH. Every later message, keystrokes included, waited behind it.
///
/// <para>
/// A lexical "no blocking on a task" gate cannot see this: nothing here waits on a task. The
/// handler simply does slow synchronous work behind an await that never yields. So the property is
/// pinned behaviourally: with the bridge already up, invoking the route hands back an incomplete
/// task, and the companion session still arrives.
/// </para>
/// </summary>
public sealed class CreateSessionDispatchTests
{
    [Fact]
    public async Task CreateSession_WithTheBridgeAlreadyUp_ReturnsBeforeBuildingTheCompanionSession()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create());
        container.LocalBridgeManager.BridgeFactory = _ => Task.FromResult<ISessionBridge?>(new IdleBridge());
        Assert.True(await container.LocalBridgeManager.TryInitializeAsync());

        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new TerminalExecutionHandler(sender, sm, container.SessionContextManager,
            container.BackgroundManager, container.PtySessionManager, container.NotificationService,
            new ConcurrentDictionary<string, string>(), container.LayoutService);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        var route = routes["createSession"](JsonDocument.Parse(
            """{ "name": "probe", "processId": "proc-1", "correlationId": "corr-cs" }""").RootElement);

        // Pre-fix this returned an already-completed task: the PowerShellHost had been built on the
        // caller's (read) thread before it got back.
        Assert.False(route.IsCompleted,
            "createSession ran to completion on its caller's thread — the transport read thread.");

        await route.WaitAsync(TimeSpan.FromMinutes(2));
        var created = transport.Snapshot().Single(m => m.Contains("\"session:created\""));
        Assert.Contains("corr-cs", created);
    }

    private sealed class IdleBridge : ISessionBridge
    {
        public string Host => "local";
#pragma warning disable CS0067
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
#pragma warning restore CS0067

        public Task<BeagleTerm.Terminal.JsonRpcResponse> SendRequestAsync(
            string method, object? @params = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task SendNotificationAsync(string method, object? @params = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
