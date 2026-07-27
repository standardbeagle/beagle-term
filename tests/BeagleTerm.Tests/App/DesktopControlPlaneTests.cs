using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for DesktopControlPlane, WindowProxy, ProcessProxy, and command routing.
/// Verifies the GUI-side PS runspace has $window and $p variables,
/// proxy methods send correct messages, and command routing dispatches properly.
/// </summary>
public class DesktopControlPlaneTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly MessageSender _sender;
    private readonly StubBridgeManager _bridgeManager;
    private readonly DesktopControlPlane _controlPlane;

    public DesktopControlPlaneTests()
    {
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);
        _bridgeManager = new StubBridgeManager();
        _controlPlane = new DesktopControlPlane(
            "desktop-1", _sender, _bridgeManager, sessionManagerId: "sm-1");
    }

    public void Dispose() => _controlPlane.Dispose();

    // ---- Phase: Desktop PS runspace creation ----

    [Fact]
    public void Runspace_IsOpenOnCreation()
    {
        Assert.True(_controlPlane.IsRunspaceOpen);
    }

    [Fact]
    public void DesktopId_MatchesConstructorArgument()
    {
        Assert.Equal("desktop-1", _controlPlane.DesktopId);
    }

    // ---- Phase: $window proxy variable ----

    [Fact]
    public void Window_Processes_ReturnsListOfProcessProxies()
    {
        var window = _controlPlane.Window;
        Assert.NotNull(window.Processes);
        Assert.Empty(window.Processes);

        // Add a process and verify it appears
        var proxy = new ProcessProxy("proc-1", _sender);
        window.AddProcess(proxy);
        Assert.Single(window.Processes);
        Assert.Equal("proc-1", window.Processes[0].ProcessId);
    }

    [Fact]
    public void Window_Foreground_ReturnsNullInitially()
    {
        Assert.Null(_controlPlane.Window.Foreground);
    }

    [Fact]
    public void Window_Foreground_ReturnsSetProcess()
    {
        var window = _controlPlane.Window;
        var proxy = new ProcessProxy("proc-fg", _sender);
        window.AddProcess(proxy);
        window.SetForeground("proc-fg");

        Assert.NotNull(window.Foreground);
        Assert.Equal("proc-fg", window.Foreground.ProcessId);
    }

    [Fact]
    public void Window_SessionManager_ReturnsSessionManagerProxy()
    {
        var sm = _controlPlane.Window.SessionManager;
        Assert.NotNull(sm);
        Assert.Equal("sm-1", sm.SessionManagerId);
    }

    [Fact]
    public void Window_SessionManager_NullWhenNoSessionManagerId()
    {
        using var plane = new DesktopControlPlane("desktop-2", _sender, _bridgeManager);
        Assert.Null(plane.Window.SessionManager);
    }

    // ---- Phase: $p alias ----

    [Fact]
    public void P_IsAliasForWindowForeground()
    {
        var window = _controlPlane.Window;
        var proxy = new ProcessProxy("proc-alias", _sender);
        window.AddProcess(proxy);
        window.SetForeground("proc-alias");

        // After updating, $p and $window.Foreground should point to same object
        _controlPlane.UpdateForegroundProxy();
        Assert.Same(window.Foreground, proxy);
    }

    // ---- Phase: ProcessProxy sends correct messages ----

    [Fact]
    public void ProcessProxy_Resize_SendsProcessResizeMessage()
    {
        var proxy = new ProcessProxy("proc-resize", _sender);
        proxy.Resize(120, 40);

        var msg = GetLastMessage();
        Assert.Equal("process:resize", msg.Type);
        Assert.Equal("proc-resize", msg.Payload.GetProperty("processId").GetString());
        Assert.Equal(120, msg.Payload.GetProperty("cols").GetInt32());
        Assert.Equal(40, msg.Payload.GetProperty("rows").GetInt32());
    }

    [Fact]
    public void ProcessProxy_Background_SendsProcessBackgroundMessage()
    {
        var proxy = new ProcessProxy("proc-bg", _sender);
        proxy.Background();

        var msg = GetLastMessage();
        Assert.Equal("process:background", msg.Type);
        Assert.Equal("proc-bg", msg.Payload.GetProperty("processId").GetString());
    }

    [Fact]
    public void ProcessProxy_Kill_SendsProcessKillMessage()
    {
        var proxy = new ProcessProxy("proc-kill", _sender);
        proxy.Kill();

        var msg = GetLastMessage();
        Assert.Equal("process:kill", msg.Type);
        Assert.Equal("proc-kill", msg.Payload.GetProperty("processId").GetString());
    }

    // ---- Phase: Command routing ----

    [Fact]
    public async Task RouteCommand_SlashX_TriggersProcessSpawn()
    {
        var route = await _controlPlane.RouteCommandAsync("/x vim");

        Assert.Equal(CommandRouteKind.ProcessSpawn, route.Kind);
        var msg = GetLastMessage();
        Assert.Equal("process:spawn", msg.Type);
        Assert.Equal("vim", msg.Payload.GetProperty("command").GetString());
        Assert.Equal("desktop-1", msg.Payload.GetProperty("desktopId").GetString());
    }

    [Fact]
    public async Task RouteCommand_PlainCommand_TriggersSmExec()
    {
        var route = await _controlPlane.RouteCommandAsync("Get-Process");

        Assert.Equal(CommandRouteKind.SmExec, route.Kind);
        var msg = GetLastMessage();
        Assert.Equal("sm:exec", msg.Type);
        Assert.Equal("Get-Process", msg.Payload.GetProperty("command").GetString());
        Assert.Equal("desktop-1", msg.Payload.GetProperty("desktopId").GetString());
        Assert.Equal("sm-1", msg.Payload.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public async Task RouteCommand_SlashView_DispatchedLocally()
    {
        var route = await _controlPlane.RouteCommandAsync("/view file.txt");

        Assert.Equal(CommandRouteKind.LocalDispatch, route.Kind);
        var msg = GetLastMessage();
        Assert.Equal("view:open", msg.Type);
        Assert.Equal("file.txt", msg.Payload.GetProperty("path").GetString());
        Assert.Equal("desktop-1", msg.Payload.GetProperty("desktopId").GetString());
    }

    [Fact]
    public async Task RouteCommand_EmptyInput_ReturnsEmpty()
    {
        var route = await _controlPlane.RouteCommandAsync("  ");
        Assert.Equal(CommandRouteKind.Empty, route.Kind);
        Assert.Empty(_transport.Snapshot());
    }

    [Fact]
    public async Task RouteCommand_SlashEdit_DispatchedLocally()
    {
        var route = await _controlPlane.RouteCommandAsync("/edit src/main.cs");

        Assert.Equal(CommandRouteKind.LocalDispatch, route.Kind);
        var msg = GetLastMessage();
        Assert.Equal("view:edit", msg.Type);
        Assert.Equal("src/main.cs", msg.Payload.GetProperty("path").GetString());
    }

    [Fact]
    public async Task RouteCommand_SlashXWithArgs_IncludesArgs()
    {
        var route = await _controlPlane.RouteCommandAsync("/x vim file.txt");

        Assert.Equal(CommandRouteKind.ProcessSpawn, route.Kind);
        var msg = GetLastMessage();
        Assert.Equal("process:spawn", msg.Type);
        Assert.Equal("vim", msg.Payload.GetProperty("command").GetString());

        var args = msg.Payload.GetProperty("args");
        Assert.Equal(JsonValueKind.Array, args.ValueKind);
        Assert.Single(args.EnumerateArray());
        Assert.Equal("file.txt", args[0].GetString());
    }

    [Fact]
    public async Task RouteCommand_UnknownSlash_SendsSlashUnknown()
    {
        var route = await _controlPlane.RouteCommandAsync("/foo bar");

        Assert.Equal(CommandRouteKind.LocalDispatch, route.Kind);
        var msg = GetLastMessage();
        Assert.Equal("slash:unknown", msg.Type);
        Assert.Equal("foo", msg.Payload.GetProperty("name").GetString());
        Assert.Equal("bar", msg.Payload.GetProperty("args").GetString());
    }

    // ---- Phase: WindowProxy process management ----

    [Fact]
    public void Window_RemoveProcess_RemovesFromList()
    {
        var window = _controlPlane.Window;
        var proxy = new ProcessProxy("proc-rm", _sender);
        window.AddProcess(proxy);
        Assert.Single(window.Processes);

        var removed = window.RemoveProcess("proc-rm");
        Assert.True(removed);
        Assert.Empty(window.Processes);
    }

    [Fact]
    public void Window_RemoveProcess_ClearsForegroundIfMatch()
    {
        var window = _controlPlane.Window;
        var proxy = new ProcessProxy("proc-fg-rm", _sender);
        window.AddProcess(proxy);
        window.SetForeground("proc-fg-rm");
        Assert.NotNull(window.Foreground);

        window.RemoveProcess("proc-fg-rm");
        Assert.Null(window.Foreground);
    }

    [Fact]
    public void Window_RemoveProcess_NonexistentReturnsFalse()
    {
        Assert.False(_controlPlane.Window.RemoveProcess("nonexistent"));
    }

    // ---- Phase: SessionManagerProxy sends correct messages ----

    [Fact]
    public void SessionManagerProxy_Exec_SendsSmExecMessage()
    {
        var sm = _controlPlane.Window.SessionManager!;
        sm.Exec("Get-ChildItem");

        var msg = GetLastMessage();
        Assert.Equal("sm:exec", msg.Type);
        Assert.Equal("Get-ChildItem", msg.Payload.GetProperty("command").GetString());
        Assert.Equal("sm-1", msg.Payload.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public void SessionManagerProxy_Cancel_SendsSmCancelMessage()
    {
        var sm = _controlPlane.Window.SessionManager!;
        sm.Cancel("exec-123");

        var msg = GetLastMessage();
        Assert.Equal("sm:cancel", msg.Type);
        Assert.Equal("sm-1", msg.Payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("exec-123", msg.Payload.GetProperty("executionId").GetString());
    }

    // ---- Phase: Dispose ----

    [Fact]
    public void Dispose_ClosesRunspace()
    {
        var plane = new DesktopControlPlane("desktop-d", _sender, _bridgeManager);
        Assert.True(plane.IsRunspaceOpen);
        plane.Dispose();
        Assert.False(plane.IsRunspaceOpen);
    }

    // ---- Helpers ----

    private (string Type, JsonElement Payload) GetLastMessage()
    {
        var messages = _transport.Snapshot();
        Assert.NotEmpty(messages);
        var doc = JsonDocument.Parse(messages[^1]);
        return (
            doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload")
        );
    }

    // ---- Test fixtures ----

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public void Clear() { while (_messages.TryDequeue(out _)) { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    /// <summary>
    /// Stub bridge manager for unit tests. The resolve-command RPC will fail,
    /// causing routing to fall through to sm:exec (which is the correct default behavior).
    /// </summary>
    private sealed class StubBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new InvalidOperationException("No bridge in unit tests");

        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        internal void SuppressWarnings()
        {
            BridgeReconnected?.Invoke(this, null!);
            BridgeReconnectFailed?.Invoke(this, null!);
        }
    }
}
