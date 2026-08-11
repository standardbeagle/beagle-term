using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Services.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.App.Handlers;

/// <summary>
/// Unit tests for <see cref="ConfigHandler"/>. Verifies that the handler
/// emits a <c>config:trace</c> message whose <c>categories</c> array mirrors
/// <see cref="BeagleTrace"/>'s currently-enabled set, including the empty-array
/// case required by the acceptance criteria (zero allocations when unset).
///
/// Serialized with the <c>BeagleTrace</c> collection because BeagleTrace holds
/// process-wide cached state that the other BeagleTrace tests also mutate.
/// </summary>
[Collection("BeagleTrace")]
public sealed class ConfigHandlerTests : IDisposable
{
    public ConfigHandlerTests()
    {
        BeagleTrace.ResetForTests();
        BeagleTrace.EnvReaderForTests = () => null;
    }

    public void Dispose()
    {
        BeagleTrace.EnvReaderForTests = null;
        BeagleTrace.ResetForTests();
    }

    private static (ConfigHandler handler, RecordingTransport transport) CreateHandler()
    {
        var transport = new RecordingTransport();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, options);
        return (new ConfigHandler(sender), transport);
    }

    [Fact]
    public async Task Subscribe_WhenBeagleTraceUnset_EmitsEmptyCategoriesArray()
    {
        BeagleTrace.EnvReaderForTests = () => null;
        BeagleTrace.ResetForTests();
        var (handler, transport) = CreateHandler();
        var register = CaptureRegister();
        handler.Register(register.Register);

        await register.Invoke("config:trace:subscribe", "{}");

        var msg = Assert.Single(transport.Messages);
        using var doc = JsonDocument.Parse(msg);
        Assert.Equal("config:trace", doc.RootElement.GetProperty("type").GetString());
        var categories = doc.RootElement.GetProperty("payload").GetProperty("categories");
        Assert.Equal(JsonValueKind.Array, categories.ValueKind);
        Assert.Equal(0, categories.GetArrayLength());
    }

    [Fact]
    public async Task Subscribe_WithRoutingEnabled_EmitsRoutingOnly()
    {
        BeagleTrace.EnvReaderForTests = () => "routing";
        BeagleTrace.ResetForTests();
        var (handler, transport) = CreateHandler();
        var register = CaptureRegister();
        handler.Register(register.Register);

        await register.Invoke("config:trace:subscribe", "{}");

        var msg = Assert.Single(transport.Messages);
        using var doc = JsonDocument.Parse(msg);
        var categories = doc.RootElement.GetProperty("payload").GetProperty("categories");
        var list = new List<string>();
        foreach (var item in categories.EnumerateArray()) list.Add(item.GetString()!);
        Assert.Equal(new[] { "routing" }, list);
    }

    [Fact]
    public async Task Subscribe_WithAllEnabled_EmitsAllAtomicCategories()
    {
        BeagleTrace.EnvReaderForTests = () => "all";
        BeagleTrace.ResetForTests();
        var (handler, transport) = CreateHandler();
        var register = CaptureRegister();
        handler.Register(register.Register);

        await register.Invoke("config:trace:subscribe", "{}");

        var msg = Assert.Single(transport.Messages);
        using var doc = JsonDocument.Parse(msg);
        var categories = doc.RootElement.GetProperty("payload").GetProperty("categories");
        var list = new List<string>();
        foreach (var item in categories.EnumerateArray()) list.Add(item.GetString()!);
        // Order is deterministic per BeagleTrace.EnabledCategoryNames.
        // "perf" gates PerfTrace (latency profiling); the frontend mirrors it to arm
        // window.__beaglePerf off the same handshake, so it must appear here too.
        Assert.Equal(new[] { "routing", "pty", "bridge", "auth", "transport", "perf" }, list);
        // "all" and "none" are NOT surfaced on the wire.
        Assert.DoesNotContain("all", list);
        Assert.DoesNotContain("none", list);
    }

    [Fact]
    public void Subscribe_RegistersOnlyConfigTraceSubscribeMessage()
    {
        var (handler, _) = CreateHandler();
        var register = CaptureRegister();
        handler.Register(register.Register);

        Assert.Equal(new[] { "config:trace:subscribe" }, register.RegisteredTypes);
    }

    [Fact]
    public async Task Subscribe_Twice_EmitsTwoMessages_ReflectingLatestState()
    {
        // First subscribe while unset.
        BeagleTrace.EnvReaderForTests = () => null;
        BeagleTrace.ResetForTests();
        var (handler, transport) = CreateHandler();
        var register = CaptureRegister();
        handler.Register(register.Register);

        await register.Invoke("config:trace:subscribe", "{}");

        // Flip env, reset cache, resubscribe.
        BeagleTrace.EnvReaderForTests = () => "bridge,pty";
        BeagleTrace.ResetForTests();
        await register.Invoke("config:trace:subscribe", "{}");

        Assert.Equal(2, transport.Messages.Count);

        using var second = JsonDocument.Parse(transport.Messages[1]);
        var categories = second.RootElement.GetProperty("payload").GetProperty("categories");
        var list = new List<string>();
        foreach (var item in categories.EnumerateArray()) list.Add(item.GetString()!);
        Assert.Contains("pty", list);
        Assert.Contains("bridge", list);
        Assert.DoesNotContain("routing", list);
    }

    private sealed class RegisterCapture
    {
        private readonly Dictionary<string, Func<JsonElement, Task>> _map = new();
        public List<string> RegisteredTypes { get; } = new();

        public void Register(string type, Func<JsonElement, Task> handler)
        {
            _map[type] = handler;
            RegisteredTypes.Add(type);
        }

        public Task Invoke(string type, string payloadJson)
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return _map[type](doc.RootElement.Clone());
        }
    }

    private static RegisterCapture CaptureRegister() => new();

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
