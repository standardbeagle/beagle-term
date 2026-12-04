using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A diagnosis is read-only. The doctor's bridge stage used to call
/// <see cref="ISessionBridgeManager.GetOrCreateBridgeAsync"/> — a full bootstrap of the host it was
/// diagnosing — and on a failing host that bootstrap raised <c>BootstrapFailed</c>, which ran the
/// doctor again. The stage now probes the bridge that is already open and never opens one.
/// </summary>
public sealed class ConnectionDoctorBridgeProbeTests
{
    private static readonly WslTransportConfig Config = new() { Distro = "doctor-probe" };

    [Fact]
    public async Task NotConnected_ReportsIt_WithoutConnecting()
    {
        var manager = new ProbeManager(canReport: true, live: null);
        var doctor = new ConnectionDoctor(_ => manager);

        var result = await doctor.CheckBridgeAsync(Config, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, manager.Connects);
        Assert.Equal("bridge", result.Stage);
        Assert.Equal(DiagnosticStatus.Warning, result.Status);
        Assert.Contains("Not connected", result.Message);
        // Connecting is offered as the user's fix, never done by the diagnosis.
        Assert.Equal("restart-daemon", result.FixAction);
    }

    [Fact]
    public async Task Connected_PingsTheLiveBridge_WithoutConnecting()
    {
        var bridge = new PingBridge();
        var manager = new ProbeManager(canReport: true, live: bridge);
        var doctor = new ConnectionDoctor(_ => manager);

        var result = await doctor.CheckBridgeAsync(Config, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, manager.Connects);
        Assert.Equal(["session.list"], bridge.Methods);
        Assert.Equal(DiagnosticStatus.Ok, result.Status);
    }

    /// <summary>
    /// The ping carries no duration cap of the doctor's own: the bridge already bounds a request
    /// on SILENCE (restarted by the daemon's heartbeat). A 15s total cap reported a busy daemon,
    /// answering slowly and heartbeating, as a failed bridge.
    /// </summary>
    [Fact]
    public async Task Ping_AddsNoDurationDeadline_OverTheBridgesSilenceDeadline()
    {
        var bridge = new PingBridge();
        var doctor = new ConnectionDoctor(_ => new ProbeManager(canReport: true, live: bridge));

        await doctor.CheckBridgeAsync(Config, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.False(bridge.TokenCancellable);
    }

    [Fact]
    public async Task ManagerThatCannotReport_IsNotAskedByConnecting()
    {
        var manager = new ProbeManager(canReport: false, live: null);
        var doctor = new ConnectionDoctor(_ => manager);

        var result = await doctor.CheckBridgeAsync(Config, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, manager.Connects);
        Assert.Equal(DiagnosticStatus.Warning, result.Status);
    }

    private sealed class ProbeManager(bool canReport, ISessionBridge? live) : ISessionBridgeManager
    {
        public int Connects;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref Connects);
            return Task.FromException<ISessionBridge>(new InvalidOperationException("bootstrap failed"));
        }

        public void RemoveBridge(TransportConfig config) { }
        public bool CanReportConnectedBridge => canReport;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => live;
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class PingBridge : ISessionBridge
    {
        public List<string> Methods { get; } = [];
        public bool? TokenCancellable { get; private set; }
        public string Host => "probe";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Methods.Add(method);
            TokenCancellable = ct.CanBeCanceled;
            return Task.FromResult(new JsonRpcResponse(1L,
                JsonDocument.Parse("""{ "sessions": [] }""").RootElement.Clone(), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }
}
