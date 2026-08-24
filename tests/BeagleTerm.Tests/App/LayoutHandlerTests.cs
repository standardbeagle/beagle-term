using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for LayoutHandler: the inbound desktop:* command surface that
/// drives the authoritative <see cref="LayoutService"/>. Read requests (restore /
/// requestLayout) reply directly; mutating commands are verified against the
/// service's in-memory snapshot and persisted store state.
/// </summary>
public class LayoutHandlerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SessionStore _store;
    private readonly LayoutService _layout;
    private readonly RecordingTransport _transport;
    private readonly LayoutHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = new();

    public LayoutHandlerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"beagleterm-layouth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new SessionStore(Path.Combine(_tempDir, "sessions.db"));
        _layout = new LayoutService(_store);

        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        _transport = new RecordingTransport();
        var sender = new MessageSender(_transport, jsonOptions);
        _handler = new LayoutHandler(sender, _layout);
        _handler.Register((type, h) => _handlers[type] = h);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private async Task Invoke(string type, string payloadJson)
        => await _handlers[type](JsonDocument.Parse(payloadJson).RootElement);

    private ParsedMessage Last()
    {
        Assert.NotEmpty(_transport.Messages);
        var doc = JsonDocument.Parse(_transport.Messages[^1]);
        return new ParsedMessage(
            doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload"));
    }

    // -- Registration ---------------------------------------------------------

    [Fact]
    public void Register_RegistersAllCommands()
    {
        foreach (var type in new[]
        {
            "desktop:restore", "desktop:requestLayout", "desktop:create", "desktop:close",
            "desktop:rename", "desktop:reorder", "desktop:setActive", "desktop:addProcess",
            "desktop:removeProcess", "desktop:setForeground", "desktop:updateProcess",
            "desktop:layout-changed",
        })
            Assert.True(_handlers.ContainsKey(type), $"Missing handler for '{type}'");
    }

    // -- Reads ----------------------------------------------------------------

    [Fact]
    public async Task Restore_EmptyDb_ReturnsOneDefaultDesktop()
    {
        await Invoke("desktop:restore", "{}");
        var msg = Last();
        Assert.Equal("desktop:restored", msg.Type);
        var desktops = msg.Payload.GetProperty("desktops");
        Assert.Equal(1, desktops.GetArrayLength());
        Assert.True(desktops[0].GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task RequestLayout_ReturnsLayoutWithActiveDesktopId()
    {
        await Invoke("desktop:requestLayout", "{}");
        var msg = Last();
        Assert.Equal("desktop:layout", msg.Type);
        Assert.True(msg.Payload.TryGetProperty("activeDesktopId", out var active));
        Assert.False(string.IsNullOrEmpty(active.GetString()));
    }

    // -- Layout-changed (bulk replace) ----------------------------------------

    [Fact]
    public async Task LayoutChanged_ReplacesAndCleansUpStaleProcesses()
    {
        await Invoke("desktop:layout-changed", """
        {
            "desktops": [
                { "id": "d1", "name": "Main", "sortOrder": 0, "isActive": true, "processes": [
                    { "id": "p1", "name": "PS1", "type": "powershell", "isForeground": true, "sortOrder": 0 },
                    { "id": "p2", "name": "PS2", "type": "powershell", "isForeground": false, "sortOrder": 1 }
                ] }
            ]
        }
        """);
        Assert.Equal(2, _store.GetProcessesForDesktop("d1").Count);

        await Invoke("desktop:layout-changed", """
        {
            "desktops": [
                { "id": "d1", "name": "Main", "sortOrder": 0, "isActive": true, "processes": [
                    { "id": "p1", "name": "PS1", "type": "powershell", "isForeground": true, "sortOrder": 0 }
                ] }
            ]
        }
        """);

        var processes = _store.GetProcessesForDesktop("d1");
        Assert.Single(processes);
        Assert.Equal("p1", processes[0].Id);
    }

    [Fact]
    public async Task LayoutChanged_RemovesStaleDesktops()
    {
        await Invoke("desktop:layout-changed", """
        {
            "desktops": [
                { "id": "d1", "name": "D1", "sortOrder": 0, "isActive": true, "processes": [] },
                { "id": "d2", "name": "D2", "sortOrder": 1, "isActive": false, "processes": [] }
            ]
        }
        """);
        Assert.Equal(2, _store.GetAllDesktops().Count);

        await Invoke("desktop:layout-changed", """
        {
            "desktops": [
                { "id": "d1", "name": "D1", "sortOrder": 0, "isActive": true, "processes": [] }
            ]
        }
        """);

        var desktops = _store.GetAllDesktops();
        Assert.Single(desktops);
        Assert.Equal("d1", desktops[0].Id);
    }

    [Fact]
    public async Task LayoutChanged_RestoreRoundtripsActiveAndForeground()
    {
        await Invoke("desktop:layout-changed", """
        {
            "desktops": [
                { "id": "d1", "name": "Main", "sortOrder": 0, "isActive": true, "processes": [
                    { "id": "p1", "name": "PS1", "type": "powershell", "isForeground": true, "sortOrder": 0, "sourceKind": "local" },
                    { "id": "p2", "name": "PS2", "type": "powershell", "isForeground": false, "sortOrder": 1, "sourceKind": "local" }
                ] },
                { "id": "d2", "name": "Secondary", "sortOrder": 1, "isActive": false, "processes": [] }
            ]
        }
        """);

        await Invoke("desktop:restore", "{}");
        var msg = Last();
        var desktops = msg.Payload.GetProperty("desktops");
        Assert.Equal(2, desktops.GetArrayLength());
        var d1 = desktops[0];
        Assert.True(d1.GetProperty("isActive").GetBoolean());
        var procs = d1.GetProperty("processes");
        Assert.True(procs[0].GetProperty("isForeground").GetBoolean());
        Assert.False(procs[1].GetProperty("isForeground").GetBoolean());
        Assert.False(desktops[1].GetProperty("isActive").GetBoolean());
    }

    // -- Commands -------------------------------------------------------------

    [Fact]
    public async Task Create_AddsDesktopAndActivates()
    {
        var before = _layout.GetLayout().Desktops.Count;
        await Invoke("desktop:create", """{ "name": "Work" }""");
        var layout = _layout.GetLayout();
        Assert.Equal(before + 1, layout.Desktops.Count);
        Assert.Equal("Work", layout.Desktops.Single(d => d.Id == layout.ActiveDesktopId).Name);
    }

    [Fact]
    public async Task Rename_ChangesName()
    {
        var id = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:rename", $$"""{ "id": "{{id}}", "name": "Renamed" }""");
        Assert.Equal("Renamed", _layout.GetLayout().Desktops[0].Name);
    }

    /// <summary>
    /// Closing a tab DETACHES it. It used to delete the desktop, which left its sessions running
    /// in the daemon with nothing pointing at them — work you could neither see nor stop.
    /// </summary>
    [Fact]
    public async Task Close_DetachesRatherThanDeleting()
    {
        var first = _layout.GetLayout().Desktops[0].Id;
        var second = _layout.CreateDesktop("B");

        await Invoke("desktop:close", $$"""{ "id": "{{second}}" }""");

        var layout = _layout.GetLayout();
        // Still there, and still holding everything it had — just not a tab.
        var detached = Assert.Single(layout.Desktops, d => d.Id == second);
        Assert.NotNull(detached.DetachedAt);
        Assert.Single(layout.Desktops, d => d.DetachedAt is null);
        Assert.Equal(first, layout.ActiveDesktopId);
    }

    [Fact]
    public async Task Reattach_BringsADetachedDesktopBack()
    {
        _layout.GetLayout();
        var second = _layout.CreateDesktop("B");
        await Invoke("desktop:close", $$"""{ "id": "{{second}}" }""");

        await Invoke("desktop:reattach", $$"""{ "id": "{{second}}" }""");

        var layout = _layout.GetLayout();
        Assert.Null(Assert.Single(layout.Desktops, d => d.Id == second).DetachedAt);
        Assert.Equal(second, layout.ActiveDesktopId);
    }

    [Fact]
    public async Task Shutdown_RemovesTheDesktop()
    {
        var first = _layout.GetLayout().Desktops[0].Id;
        var second = _layout.CreateDesktop("B");

        await Invoke("desktop:shutdown", $$"""{ "id": "{{second}}" }""");

        var layout = _layout.GetLayout();
        Assert.Single(layout.Desktops);
        Assert.Equal(first, layout.Desktops[0].Id);
    }

    [Fact]
    public async Task SetActive_ChangesActiveDesktop()
    {
        var first = _layout.GetLayout().Desktops[0].Id;
        var second = _layout.CreateDesktop("B");
        await Invoke("desktop:setActive", $$"""{ "id": "{{first}}" }""");
        Assert.Equal(first, _layout.GetLayout().ActiveDesktopId);
    }

    [Fact]
    public async Task AddProcess_ThenSetForeground_ThenRemove()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p1", "name": "PS", "type": "powershell" } }
        """);
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p2", "name": "PTY", "type": "pty" } }
        """);
        Assert.Equal(2, _layout.GetLayout().Desktops[0].Processes.Count);

        await Invoke("desktop:setForeground", $$"""{ "desktopId": "{{d}}", "processId": "p2" }""");
        Assert.Equal("p2", _layout.GetLayout().Desktops[0].ForegroundProcessId);

        await Invoke("desktop:removeProcess", """{ "processId": "p2" }""");
        var desktop = _layout.GetLayout().Desktops[0];
        Assert.Single(desktop.Processes);
        Assert.Equal("p1", desktop.ForegroundProcessId);
    }

    [Fact]
    public async Task UpdateProcess_ChangesState()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p1", "name": "PS", "type": "powershell" } }
        """);
        await Invoke("desktop:updateProcess", """{ "processId": "p1", "state": "exited" }""");
        Assert.Equal("exited", _layout.GetLayout().Desktops[0].Processes[0].State);
    }

    private sealed record ParsedMessage(string Type, JsonElement Payload);

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void Suppress() => MessageReceived?.Invoke("");
    }
}
