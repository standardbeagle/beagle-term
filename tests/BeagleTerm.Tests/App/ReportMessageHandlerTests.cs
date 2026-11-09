using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Reports;
using Xunit;

namespace BeagleTerm.Tests.App;

public class ReportMessageHandlerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"report-handler-{Guid.NewGuid():N}");
    private readonly Transport _transport = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ReportMessageHandlerTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var builder = new ReportBuilder(new Redactor(@"C:\Users\dev", "jdoe", "ANDY-PC"), () => null);
        new ReportMessageHandler(sender, builder, _dir).Register((t, h) => _routes[t] = h);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* temp */ } }

    private Task Send(string type, object payload)
        => _routes[type](JsonDocument.Parse(JsonSerializer.Serialize(payload)).RootElement);

    private (string Type, JsonElement Payload) Last()
    {
        var doc = JsonDocument.Parse(_transport.Messages[^1]);
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    [Fact]
    public async Task Preview_RepliesWithRedactedText_AndEchoesTheCorrelationId()
    {
        await Send("report:preview", new { title = "Hang on ANDY-PC", description = "token=abcdef123456", correlationId = "c-1" });
        var (type, p) = Last();
        Assert.Equal("report:preview:result", type);
        Assert.Equal("c-1", p.GetProperty("correlationId").GetString());
        var md = p.GetProperty("markdown").GetString()!;
        Assert.DoesNotContain("ANDY-PC", md);
        Assert.DoesNotContain("abcdef123456", md);
        Assert.True(p.GetProperty("redacted").GetBoolean());
    }

    [Fact]
    public async Task Save_WritesBothFiles_UnderItsOwnDirectory_AndReportsThePath()
    {
        await Send("report:save", new { title = "x", description = "y", correlationId = "c-2" });
        var (type, p) = Last();
        Assert.Equal("report:save:result", type);
        var folder = p.GetProperty("path").GetString()!;
        Assert.StartsWith(_dir, folder);
        Assert.True(File.Exists(Path.Combine(folder, "report.md")));
        Assert.True(File.Exists(Path.Combine(folder, "state.json")));
        using var _ = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "state.json")));
    }

    [Fact]
    public async Task Save_IgnoresAnyPathTheRendererSends()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), $"must-not-exist-{Guid.NewGuid():N}");
        await Send("report:save", new { title = "x", directory = elsewhere, path = elsewhere, correlationId = "c-3" });
        Assert.False(Directory.Exists(elsewhere));
        Assert.StartsWith(_dir, Last().Payload.GetProperty("path").GetString()!);
    }

    [Fact]
    public async Task Save_KeepsOnlyTheNewestReports()
    {
        for (var i = 0; i < ReportMessageHandler.Retained + 3; i++)
        {
            await Send("report:save", new { title = $"r{i}", correlationId = $"c-{i}" });
            await Task.Delay(15); // distinct creation times
        }
        Assert.Equal(ReportMessageHandler.Retained, Directory.GetDirectories(_dir, "report-*").Length);
    }

    [Fact]
    public void ParseRequest_DefaultsToRedactedAndEverythingIncluded()
    {
        var r = ReportMessageHandler.ParseRequest(JsonDocument.Parse("{}").RootElement);
        Assert.True(r.Redact);
        Assert.True(r.IncludeEnvironment && r.IncludeLog && r.IncludeClientState);
        Assert.Equal("bug", r.Category);
    }

    [Fact]
    public void ParseRequest_TakesClientStateObjectAsRawJson_AndIgnoresAScalar()
    {
        var obj = ReportMessageHandler.ParseRequest(JsonDocument.Parse("{\"clientState\":{\"errors\":[1]}}").RootElement);
        Assert.Equal("{\"errors\":[1]}", obj.ClientStateJson);
        var scalar = ReportMessageHandler.ParseRequest(JsonDocument.Parse("{\"clientState\":\"x\"}").RootElement);
        Assert.Null(scalar.ClientStateJson);
    }

    private sealed class Transport : IMessageTransport
    {
        public List<string> Messages { get; } = new();
        public event Action<string>? MessageReceived;
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void Suppress() => MessageReceived?.Invoke("");
    }
}
