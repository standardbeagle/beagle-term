using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Settings → Add-ons waits for the answer to a switch or a rescan, so each one answers with the request's ids and says
/// when it did not happen. They used to answer without ids, and an unknown name counted as done.
/// </summary>
public sealed class PluginsHandlerReplyTests : IDisposable
{
    private readonly TestTempDir _tempDir = TestTempDir.Create("plugins-handler");
    private readonly List<string> _messages = new();
    private readonly SessionManager _sessionManager = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly string _pluginsDir;
    private readonly string _configPath;

    public PluginsHandlerReplyTests()
    {
        _pluginsDir = Path.Combine(_tempDir.Path, "plugins");
        _configPath = Path.Combine(_tempDir.Path, "config", "plugins.kdl");
        AddPlugin("metrics");
        var service = new PluginService(_pluginsDir, _configPath);
        service.ScanPlugins();
        var sender = new MessageSender(new Transport(_messages), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        new PluginsHandler(sender, service, _sessionManager).Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _sessionManager.Dispose();
        _tempDir.Dispose();
    }

    [Theory]
    [InlineData("plugins:enable", true)]
    [InlineData("plugins:disable", false)]
    public async Task ASwitch_AnswersWithTheRequestsIds_ThenSendsTheList(string type, bool enabled)
    {
        var sent = await AskAsync(type, """{ "name": "metrics", "correlationId": "c1" }""");

        Assert.Equal([$"{type}:result", "plugins:list:result"], sent.Select(m => m.Type));
        Assert.Equal("c1", sent[0].Payload.GetProperty("correlationId").GetString());
        Assert.Equal("metrics", sent[0].Payload.GetProperty("name").GetString());
        Assert.True(sent[0].Payload.GetProperty("success").GetBoolean());
        Assert.Equal(enabled, Assert.Single(sent[1].Payload.GetProperty("plugins").EnumerateArray()).GetProperty("enabled").GetBoolean());
    }

    [Theory]
    [InlineData("plugins:enable", """{ "name": "gone", "correlationId": "c1" }""")]
    [InlineData("plugins:disable", """{ "name": "gone", "correlationId": "c1" }""")]
    [InlineData("plugins:disable", """{ "correlationId": "c1" }""")]
    public async Task ASwitchOfAPluginThatIsNotThere_IsAnsweredAsAFailure(string type, string payload)
    {
        var reply = Assert.Single(await AskAsync(type, payload));

        Assert.Equal($"{type}:result", reply.Type);
        Assert.Equal("c1", reply.Payload.GetProperty("correlationId").GetString());
        Assert.False(reply.Payload.GetProperty("success").GetBoolean());
        Assert.Contains("no plugin with that name", reply.Payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ASwitchThatCannotBeSaved_IsAFailureWithoutThePath_AndLeavesThePluginAsItWas()
    {
        Directory.CreateDirectory(_configPath); // a directory where the file belongs: it cannot be written

        var reply = Assert.Single(await AskAsync("plugins:disable", """{ "name": "metrics", "correlationId": "c1" }"""));

        Assert.False(reply.Payload.GetProperty("success").GetBoolean());
        Assert.DoesNotContain(_tempDir.Path, reply.Payload.GetProperty("error").GetString());
        var list = Assert.Single(await AskAsync("plugins:list", "{}"));
        Assert.True(Assert.Single(list.Payload.GetProperty("plugins").EnumerateArray()).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task ARescan_SendsTheNewListBeforeItsAnswer()
    {
        AddPlugin("late");

        var sent = await AskAsync("plugins:refresh", """{ "correlationId": "c2" }""");

        Assert.Equal(["plugins:list:result", "plugins:refresh:result"], sent.Select(m => m.Type));
        Assert.Equal(2, sent[0].Payload.GetProperty("plugins").GetArrayLength());
        Assert.Equal("c2", sent[1].Payload.GetProperty("correlationId").GetString());
        Assert.True(sent[1].Payload.GetProperty("success").GetBoolean());
    }

    private void AddPlugin(string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_pluginsDir, name)).FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.kdl"), $$"""
            plugin {
                name "{{name}}"
                version "1.0.0"
            }
            """);
    }

    private async Task<List<(string Type, JsonElement Payload)>> AskAsync(string type, string payload)
    {
        _messages.Clear();
        await _routes[type](JsonDocument.Parse(payload).RootElement);
        return _messages.Select(m => JsonDocument.Parse(m).RootElement)
            .Select(m => (m.GetProperty("type").GetString()!, m.GetProperty("payload"))).ToList();
    }

    private sealed class Transport(List<string> messages) : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
