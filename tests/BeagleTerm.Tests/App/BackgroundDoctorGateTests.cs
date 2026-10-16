using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// One failing SSH host logged ~346 background-diagnostics runs in ~30s: the doctor's own bridge
/// probe is a failed bootstrap on the same host, which raises <c>BootstrapFailed</c>, which ran the
/// doctor again. Background diagnostics are single-flight per connection key, with a cooldown.
/// </summary>
public sealed class BackgroundDoctorGateTests
{
    [Fact]
    public void Gate_IsSingleFlightPerKey_ThenCoolsDown()
    {
        var now = new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);
        var gate = new BackgroundDoctorGate(TimeSpan.FromSeconds(60), () => now);

        Assert.True(gate.TryBegin("host-a"));
        Assert.False(gate.TryBegin("host-a"));      // in flight
        Assert.True(gate.TryBegin("host-b"));       // another key is independent
        gate.End("host-a");

        now += TimeSpan.FromSeconds(30);
        Assert.False(gate.TryBegin("host-a"));      // cooling down
        now += TimeSpan.FromSeconds(31);
        Assert.True(gate.TryBegin("host-a"));
    }

    [Fact]
    public async Task ATriggerRaisedByTheDoctorsOwnProbe_DoesNotStartAnotherRun()
    {
        var sender = new MessageSender(new NullTransport(), new JsonSerializerOptions());
        var handler = new WorkspaceMessageHandler(sender, null!, null!,
            new TransportResolver(new NullBridgeManager(), new NullBridgeManager()),
            new ConcurrentDictionary<string, int?>(), new ConcurrentDictionary<string, long>(),
            new ConcurrentDictionary<string, byte>());
        var config = new WorkspaceTransportConfig { Hostname = "100.64.0.10", Username = "beagle" };

        var runs = 0;
        handler.DoctorRunner = async (key, cfg) =>
        {
            Interlocked.Increment(ref runs);
            // The doctor's bridge check fails its bootstrap, which raises BootstrapFailed again —
            // several times over, as every routed request to the host does.
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => handler.RunBackgroundDoctorAsync(key, cfg)));
        };

        await handler.RunBackgroundDoctorAsync("beagle@100.64.0.10:22", config).WaitAsync(TimeSpan.FromSeconds(10));
        // And the next failure right after the run ends is inside the cooldown.
        await handler.RunBackgroundDoctorAsync("beagle@100.64.0.10:22", config).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, runs);
    }

    private sealed class NullTransport : IMessageTransport
    {
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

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
