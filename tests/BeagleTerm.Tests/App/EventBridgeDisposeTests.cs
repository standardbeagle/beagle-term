using System.Reflection;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Fix-4: EventBridge must release every event subscription on Dispose,
/// especially handlers attached to the static singleton
/// <see cref="WorkspaceConnectionManager.Default"/> which otherwise leaks
/// across MessageRouter recreation (hot-reload, multi-instance, tests).
/// </summary>
// Serial: the first test asserts an exact subscriber COUNT on the singleton (baseline + 1), and any
// EventBridge wired by a test in a parallel collection moves that count.
[Collection("ConnectionManagerSingleton")]
public class EventBridgeDisposeTests
{
    [Fact]
    public void Dispose_RemovesConnectionStateChangedHandler_FromStaticSingleton()
    {
        var baseline = GetConnectionStateChangedSubscriberCount();

        using (var sm = new SessionManager())
        using (var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch()))
        {
            var sender = new MessageSender(new NullTransport(), new JsonSerializerOptions());
            var bridge = new EventBridge(sender, container);
            bridge.WireAll();

            var afterWire = GetConnectionStateChangedSubscriberCount();
            Assert.Equal(baseline + 1, afterWire);

            bridge.Dispose();

            var afterDispose = GetConnectionStateChangedSubscriberCount();
            Assert.Equal(baseline, afterDispose);
        }
    }

    [Fact]
    public void Dispose_TwoBridges_LeavesNoLeakedSubscribers_OnStaticSingleton()
    {
        var baseline = GetConnectionStateChangedSubscriberCount();

        using var sm1 = new SessionManager();
        using var sm2 = new SessionManager();
        using var c1 = new ServiceContainer(sm1, TempStore.Create(), paths: PrivatePaths.Scratch());
        using var c2 = new ServiceContainer(sm2, TempStore.Create(), paths: PrivatePaths.Scratch());

        var s1 = new MessageSender(new NullTransport(), new JsonSerializerOptions());
        var s2 = new MessageSender(new NullTransport(), new JsonSerializerOptions());

        var b1 = new EventBridge(s1, c1);
        var b2 = new EventBridge(s2, c2);
        b1.WireAll();
        b2.WireAll();

        Assert.Equal(baseline + 2, GetConnectionStateChangedSubscriberCount());

        b1.Dispose();
        b2.Dispose();

        Assert.Equal(baseline, GetConnectionStateChangedSubscriberCount());
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var sender = new MessageSender(new NullTransport(), new JsonSerializerOptions());
        var bridge = new EventBridge(sender, container);
        bridge.WireAll();

        bridge.Dispose();
        var ex = Record.Exception(() => bridge.Dispose());

        Assert.Null(ex);
    }

    [Fact]
    public void Dispose_RemovesJobManagerHandlers()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var jobManager = container.SessionManager.JobManager;

        var baselineCreated = GetSubscriberCount(jobManager, "JobCreated");
        var baselineState = GetSubscriberCount(jobManager, "JobStateChanged");
        var baselineRemoved = GetSubscriberCount(jobManager, "JobRemoved");
        var baselineOutput = GetSubscriberCount(jobManager, "JobOutputAvailable");

        var sender = new MessageSender(new NullTransport(), new JsonSerializerOptions());
        var bridge = new EventBridge(sender, container);
        bridge.WireAll();

        Assert.Equal(baselineCreated + 1, GetSubscriberCount(jobManager, "JobCreated"));
        Assert.Equal(baselineState + 1, GetSubscriberCount(jobManager, "JobStateChanged"));
        Assert.Equal(baselineRemoved + 1, GetSubscriberCount(jobManager, "JobRemoved"));
        Assert.Equal(baselineOutput + 1, GetSubscriberCount(jobManager, "JobOutputAvailable"));

        bridge.Dispose();

        Assert.Equal(baselineCreated, GetSubscriberCount(jobManager, "JobCreated"));
        Assert.Equal(baselineState, GetSubscriberCount(jobManager, "JobStateChanged"));
        Assert.Equal(baselineRemoved, GetSubscriberCount(jobManager, "JobRemoved"));
        Assert.Equal(baselineOutput, GetSubscriberCount(jobManager, "JobOutputAvailable"));
    }

    private static int GetConnectionStateChangedSubscriberCount()
        => GetSubscriberCount(WorkspaceConnectionManager.Default, "ConnectionStateChanged");

    private static int GetSubscriberCount(object owner, string eventName)
    {
        var t = owner.GetType();
        // Compiler-generated backing field for `event X` is a private delegate field
        // sharing the event's name. Walk inheritance chain for safety.
        FieldInfo? f = null;
        for (var cur = t; cur != null && f == null; cur = cur.BaseType)
        {
            f = cur.GetField(eventName,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        }
        if (f == null)
            throw new InvalidOperationException($"No backing field for event '{eventName}' on {t.FullName}");

        var del = f.GetValue(owner) as MulticastDelegate;
        return del?.GetInvocationList().Length ?? 0;
    }

    private sealed class NullTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
