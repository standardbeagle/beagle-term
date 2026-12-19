using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

public sealed class DialogMessageHandlerTests
{
    private sealed class RecordingTransport : IMessageTransport
    {
        public List<string> Messages { get; } = [];
        public event Action<string>? MessageReceived;
        public void Send(string message) => Messages.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    private static (Func<JsonElement, Task> handle, RecordingTransport transport) Build(Func<bool, string?, Task<string[]>>? pick)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Func<JsonElement, Task>? route = null;
        new DialogMessageHandler(sender, pick).Register((_, h) => route = h);
        return (route!, transport);
    }

    private static JsonElement Payload(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;

    private static JsonElement Last(RecordingTransport t, out string type)
    {
        var doc = JsonDocument.Parse(t.Messages.Last());
        type = doc.RootElement.GetProperty("type").GetString()!;
        return doc.RootElement.GetProperty("payload");
    }

    [Theory]
    [InlineData("files", false)]
    [InlineData("folders", true)]
    public async Task Pick_AsksForTheRightKind_AndEchoesTheRequestId(string kind, bool folders)
    {
        bool? asked = null;
        var (handle, t) = Build((f, _) => { asked = f; return Task.FromResult(new[] { "C:\\a.txt", "C:\\b" }); });

        await handle(Payload(new { kind, correlationId = "c1" }));

        Assert.Equal(folders, asked);
        var p = Last(t, out var type);
        Assert.Equal("dialog:pick:result", type);
        Assert.Equal("c1", p.GetProperty("correlationId").GetString());
        Assert.Equal(2, p.GetProperty("paths").GetArrayLength());
    }

    [Fact]
    public async Task Cancel_IsAnEmptyList_NotAnError()
    {
        var (handle, t) = Build((_, _) => Task.FromResult(Array.Empty<string>()));
        await handle(Payload(new { kind = "files", correlationId = "c2" }));
        var p = Last(t, out var type);
        Assert.Equal("dialog:pick:result", type);
        Assert.Equal(0, p.GetProperty("paths").GetArrayLength());
    }

    [Fact]
    public async Task NoWindow_IsAnError_NotAHang()
    {
        var (handle, t) = Build(null);
        await handle(Payload(new { kind = "files", correlationId = "c3" }));
        var p = Last(t, out var type);
        Assert.Equal("dialog:pick:error", type);
        Assert.Equal("c3", p.GetProperty("correlationId").GetString());
        Assert.Equal(DialogMessageHandler.NoWindowMessage, p.GetProperty("error").GetString());
    }

    [Fact]
    public async Task APickerThatThrows_RepliesAFixedMessage()
    {
        var (handle, t) = Build((_, _) => throw new InvalidOperationException("secret internals"));
        await handle(Payload(new { kind = "files", correlationId = "c4" }));
        var p = Last(t, out _);
        Assert.Equal(DialogMessageHandler.FailedMessage, p.GetProperty("error").GetString());
        Assert.DoesNotContain("secret", p.ToString());
    }
}
