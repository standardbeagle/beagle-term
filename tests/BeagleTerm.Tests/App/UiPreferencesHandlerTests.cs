using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for <see cref="UiPreferencesHandler"/> covering the ui:pref:get,
/// ui:pref:set, and ui:pref:list message contracts plus reconnect / concurrent
/// write semantics. Uses <see cref="SessionStoreFixture"/> for temp-DB setup
/// (added in iteration 8 / task vpdA0VdA277h).
/// </summary>
public class UiPreferencesHandlerTests : IDisposable
{
    private readonly SessionStoreFixture _fixture;
    private readonly RecordingTransport _transport;
    private readonly MessageSender _sender;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes;
    private readonly UiPreferencesHandler _handler;

    public UiPreferencesHandlerTests()
    {
        _fixture = new SessionStoreFixture();
        _transport = new RecordingTransport();
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        _sender = new MessageSender(_transport, jsonOptions);

        _handler = new UiPreferencesHandler(_sender, _fixture.OpenStore());
        _routes = new Dictionary<string, Func<JsonElement, Task>>();
        _handler.Register((type, h) => _routes[type] = h);
    }

    public void Dispose() => _fixture.Dispose();

    private Task Dispatch(string type, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var element = JsonDocument.Parse(json).RootElement;
        return _routes[type](element);
    }

    private List<(string Type, JsonElement Payload)> GetMessages()
    {
        var results = new List<(string, JsonElement)>();
        foreach (var raw in _transport.Messages)
        {
            var doc = JsonDocument.Parse(raw);
            var type = doc.RootElement.GetProperty("type").GetString()!;
            var payload = doc.RootElement.GetProperty("payload");
            results.Add((type, payload));
        }
        return results;
    }

    // ---- Registration ----

    [Fact]
    public void AllUiPrefHandlers_Registered()
    {
        Assert.True(_routes.ContainsKey("ui:pref:get"));
        Assert.True(_routes.ContainsKey("ui:pref:set"));
        Assert.True(_routes.ContainsKey("ui:pref:list"));
    }

    // ---- ui:pref:delete, plain ----

    [Fact]
    public async Task Delete_OfAPlainKey_RemovesIt_AndNothingElse()
    {
        await Dispatch("ui:pref:set", new { key = "chat.draft.a", value = "half a question" });
        await Dispatch("ui:pref:set", new { key = "chat.draft.ab", value = "another" });

        await Dispatch("ui:pref:delete", new { key = "chat.draft.a", correlationId = "c1" });
        await Dispatch("ui:pref:get", new { key = "chat.draft.a" });
        await Dispatch("ui:pref:get", new { key = "chat.draft.ab" });

        var said = GetMessages();
        Assert.Equal("c1", Assert.Single(said, m => m.Type == "ui:pref:delete:result").Payload.GetProperty("correlationId").GetString());
        Assert.Equal([null, "another"], said.Where(m => m.Type == "ui:pref:value").Select(m => m.Payload.GetProperty("value").GetString()));
    }

    [Fact]
    public async Task Delete_OfAThreadMark_StillNeedsItsStamp()
    {
        await Dispatch("ui:pref:delete", new { key = "inbox.t.x", correlationId = "c1" });
        Assert.Equal("ui:pref:delete:error", Assert.Single(GetMessages()).Type);
    }

    // ---- ui:pref:get ----

    [Fact]
    public async Task Get_MissingKey_ReturnsValueNull()
    {
        await Dispatch("ui:pref:get", new { key = "sidebar.collapsed" });

        var msg = Assert.Single(GetMessages());
        Assert.Equal("ui:pref:value", msg.Type);
        Assert.Equal("sidebar.collapsed", msg.Payload.GetProperty("key").GetString());
        Assert.Equal(JsonValueKind.Null, msg.Payload.GetProperty("value").ValueKind);
    }

    [Fact]
    public async Task Get_MissingKeyProperty_ReturnsError()
    {
        await Dispatch("ui:pref:get", new { });

        var msg = Assert.Single(GetMessages());
        Assert.Equal("ui:pref:error", msg.Type);
        Assert.Contains("ui:pref:get", msg.Payload.GetProperty("error").GetString());
    }

    // ---- ui:pref:set + roundtrip ----

    [Fact]
    public async Task SetThenGet_RoundTripsValue()
    {
        await Dispatch("ui:pref:set", new { key = "sidebar.width", value = "240" });
        await Dispatch("ui:pref:get", new { key = "sidebar.width" });

        var msgs = GetMessages();
        Assert.Equal(2, msgs.Count);
        Assert.Equal("ui:pref:saved", msgs[0].Type);
        Assert.Equal("sidebar.width", msgs[0].Payload.GetProperty("key").GetString());

        Assert.Equal("ui:pref:value", msgs[1].Type);
        Assert.Equal("240", msgs[1].Payload.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Set_MissingValue_ReturnsError()
    {
        await Dispatch("ui:pref:set", new { key = "k1" });

        var msg = Assert.Single(GetMessages());
        Assert.Equal("ui:pref:error", msg.Type);
    }

    // ---- ui:pref:list ----

    [Fact]
    public async Task List_ReturnsAllSetPrefs()
    {
        await Dispatch("ui:pref:set", new { key = "sidebar.width", value = "240" });
        await Dispatch("ui:pref:set", new { key = "sidebar.collapsed", value = "true" });
        await Dispatch("ui:pref:set", new { key = "theme", value = "dark" });
        _transport.Messages.Clear();

        await Dispatch("ui:pref:list", new { });

        var msg = Assert.Single(GetMessages());
        Assert.Equal("ui:pref:list:result", msg.Type);
        var prefs = msg.Payload.GetProperty("prefs");
        Assert.Equal("240", prefs.GetProperty("sidebar.width").GetString());
        Assert.Equal("true", prefs.GetProperty("sidebar.collapsed").GetString());
        Assert.Equal("dark", prefs.GetProperty("theme").GetString());
    }

    // ---- Concurrent set: last-writer-wins ----

    [Fact]
    public async Task ConcurrentSet_SameKey_LastWriterWins()
    {
        // Two simulated clients hammer the same key in parallel.
        // SessionStore serializes writes through its internal _writeLock,
        // so the final value must equal one of the inputs (no torn writes),
        // and a follow-up read must agree with the value the store reports.
        const int iterations = 50;
        var clientA = Task.Run(async () =>
        {
            for (var i = 0; i < iterations; i++)
                await Dispatch("ui:pref:set", new { key = "shared.key", value = $"A-{i}" });
        });
        var clientB = Task.Run(async () =>
        {
            for (var i = 0; i < iterations; i++)
                await Dispatch("ui:pref:set", new { key = "shared.key", value = $"B-{i}" });
        });

        await Task.WhenAll(clientA, clientB);

        var finalValue = _fixture.OpenStore().GetUiPreference("shared.key");
        Assert.NotNull(finalValue);
        Assert.True(
            finalValue!.StartsWith("A-") || finalValue.StartsWith("B-"),
            $"unexpected value '{finalValue}' — torn write?");

        // Single row, no duplicates from race.
        Assert.Single(_fixture.OpenStore().GetAllUiPreferences());
    }

    // ---- Reconnect: store close/reopen preserves prefs ----

    [Fact]
    public async Task Reconnect_AfterStoreCloseReopen_PrefsSurvive()
    {
        // Set via handler, force-close the store (simulates GUI disconnect / process
        // restart), then reopen and re-register the handler. Per tmux architecture,
        // session server is the source of truth — UI prefs MUST survive.
        await Dispatch("ui:pref:set", new { key = "sidebar.width", value = "320" });
        await Dispatch("ui:pref:set", new { key = "sidebar.collapsed", value = "false" });

        _fixture.ForceClose();

        var reopened = _fixture.OpenStore();
        var newTransport = new RecordingTransport();
        var newSender = new MessageSender(newTransport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var newHandler = new UiPreferencesHandler(newSender, reopened);
        var newRoutes = new Dictionary<string, Func<JsonElement, Task>>();
        newHandler.Register((type, h) => newRoutes[type] = h);

        var json = JsonSerializer.Serialize(new { key = "sidebar.width" });
        await newRoutes["ui:pref:get"](JsonDocument.Parse(json).RootElement);

        var raw = Assert.Single(newTransport.Messages);
        var doc = JsonDocument.Parse(raw);
        Assert.Equal("ui:pref:value", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("320", doc.RootElement.GetProperty("payload").GetProperty("value").GetString());
    }

    // ---- Test helpers ----

    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }
}
