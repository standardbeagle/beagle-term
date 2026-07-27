using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Subscription discipline for <see cref="WorkspaceMessageHandler"/> against the
/// <see cref="WorkspaceConnectionManager.Default"/> singleton.
///
/// <c>Register()</c> subscribed to <c>Reconnected</c> and <c>BootstrapFailed</c> on that static
/// singleton with ANONYMOUS lambdas and no unsubscribe path — the handler was not even
/// IDisposable. Every GUI reconnect builds a fresh MessageRouter and therefore a fresh
/// WorkspaceMessageHandler, so subscriptions accumulated on a publisher that outlives them all,
/// and the lambdas could not be removed even manually (no reference was kept).
///
/// Consequence after N reconnects: one Reconnected event runs N session reconciliations and one
/// BootstrapFailed runs N concurrent connection doctors — each doing real bridge RPC / SSH work —
/// plus every dead router graph is pinned against GC. This is the exact failure
/// .claude/rules/event-subscriptions.md exists to prevent, and the allowlist entry excusing it
/// ("handler recreated with router") described the leak rather than justifying it.
///
/// The assertion inspects only THIS handler's own delegates, so it is unaffected by other test
/// classes that also construct a WorkspaceMessageHandler against the same singleton.
/// </summary>
public class WorkspaceMessageHandlerSubscriptionTests
{
    [Theory]
    [InlineData("Reconnected")]
    [InlineData("BootstrapFailed")]
    public void Dispose_RemovesTheHandlersOwnSubscriptionFromTheSingleton(string eventName)
    {
        var handler = CreateHandler();
        handler.Register((_, _) => { });

        Assert.True(IsSubscribed(eventName, handler),
            $"expected {eventName} to be subscribed after Register()");

        handler.Dispose();

        Assert.False(IsSubscribed(eventName, handler),
            $"{eventName} still references the disposed handler — it leaks across GUI reconnects");
    }

    [Fact]
    public void RepeatedRegisterDisposeCycles_LeaveNoResidualSubscriptions()
    {
        // Models the real reconnect loop: a new router (and handler) per reconnect.
        var handlers = new List<WorkspaceMessageHandler>();
        for (var i = 0; i < 5; i++)
        {
            var handler = CreateHandler();
            handler.Register((_, _) => { });
            handlers.Add(handler);
        }

        foreach (var handler in handlers)
            handler.Dispose();

        foreach (var handler in handlers)
        {
            Assert.False(IsSubscribed("Reconnected", handler));
            Assert.False(IsSubscribed("BootstrapFailed", handler));
        }
    }

    // ---- helpers -----------------------------------------------------------

    private static WorkspaceMessageHandler CreateHandler() =>
        new(new MessageSender(new NullTransport(), new JsonSerializerOptions()),
            null!, null!,
            new TransportResolver(new NullBridgeManager(), new NullBridgeManager()),
            new ConcurrentDictionary<string, int?>(),
            new ConcurrentDictionary<string, long>(),
            new ConcurrentDictionary<string, byte>());

    /// <summary>
    /// True when any delegate on the singleton's <paramref name="eventName"/> invocation list is
    /// owned by <paramref name="owner"/> — either the handler itself or a closure over it.
    /// </summary>
    private static bool IsSubscribed(string eventName, WorkspaceMessageHandler owner)
    {
        var field = typeof(WorkspaceConnectionManager).GetField(
            eventName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);

        if (field!.GetValue(WorkspaceConnectionManager.Default) is not Delegate handler)
            return false;

        return handler.GetInvocationList().Any(d => OwnedBy(d.Target, owner));
    }

    /// <summary>
    /// A lambda declared inside the handler closes over <c>this</c>, so its Target is either the
    /// handler or a compiler-generated closure holding it. Walk one level of closure fields.
    /// </summary>
    private static bool OwnedBy(object? target, WorkspaceMessageHandler owner)
    {
        if (target is null) return false;
        if (ReferenceEquals(target, owner)) return true;

        return target.GetType()
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(f => ReferenceEquals(f.GetValue(target), owner));
    }

    private sealed class NullTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    /// <summary>Only present so TransportResolver has non-null dependencies; never invoked here.</summary>
    private sealed class NullBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new NotSupportedException();
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }
}
