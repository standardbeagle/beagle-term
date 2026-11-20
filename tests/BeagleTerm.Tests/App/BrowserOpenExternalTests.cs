using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Browser;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// browser:openExternal — the system-browser half of a page a program asked for. The address can come
/// from a program on a remote host, so the window refuses anything but http/https itself, and answers
/// every request on its own correlation id.
/// </summary>
public sealed class BrowserOpenExternalTests : IDisposable
{
    private readonly Transport _transport = new();
    private readonly BrowserHub _hub;
    private readonly List<string> _launched = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public BrowserOpenExternalTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _hub = new BrowserHub(sender);
        new BrowserMessageHandler(sender, _hub, url => _launched.Add(url)).Register((type, fn) => _routes[type] = fn);
    }

    public void Dispose() => _hub.Dispose();

    private sealed class Transport : IMessageTransport
    {
        public ConcurrentQueue<JsonElement> Sent { get; } = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => Sent.Enqueue(JsonDocument.Parse(message).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private async Task<JsonElement> OpenAsync(string urlJson)
    {
        await _routes["browser:openExternal"](JsonDocument.Parse($"{{\"url\":{urlJson},\"correlationId\":\"c-1\"}}").RootElement.Clone());
        return Assert.Single(_transport.Sent);
    }

    [Fact]
    public async Task AnHttpsAddress_IsOpened_AndTheReplyCarriesTheRequestsId()
    {
        var reply = await OpenAsync("\"https://accounts.example.com/auth?redirect_uri=http%3A%2F%2Flocalhost%3A8085%2F\"");

        Assert.Equal("browser:openExternal:result", reply.GetProperty("type").GetString());
        Assert.Equal("c-1", reply.GetProperty("payload").GetProperty("correlationId").GetString());
        Assert.Equal("https://accounts.example.com/auth?redirect_uri=http%3A%2F%2Flocalhost%3A8085%2F", Assert.Single(_launched));
    }

    [Theory]
    [InlineData("\"file:///C:/Windows/System32/calc.exe\"")]
    [InlineData("\"calc.exe\"")]
    [InlineData("\"javascript:alert(1)\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public async Task AnythingButHttpOrHttps_IsRefused_AndNothingIsLaunched(string urlJson)
    {
        var reply = await OpenAsync(urlJson);

        Assert.Equal("browser:openExternal:error", reply.GetProperty("type").GetString());
        Assert.Equal("c-1", reply.GetProperty("payload").GetProperty("correlationId").GetString());
        Assert.Empty(_launched);
    }

    [Fact]
    public void TheAddressHandedToTheShell_IsReserializedFromItsParse()
    {
        Assert.Equal("http://localhost:5173/", BrowserMessageHandler.ExternalUrl("http://localhost:5173"));
        Assert.Null(BrowserMessageHandler.ExternalUrl("https://example.com/?q=" + new string('a', BrowserMessageHandler.MaxExternalUrlChars)));
    }

    [Fact]
    public async Task ALaunchThatFails_IsAnErrorReply_NotASilence()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new BrowserMessageHandler(sender, _hub, _ => throw new InvalidOperationException("no browser")).Register((t, fn) => routes[t] = fn);

        await routes["browser:openExternal"](JsonDocument.Parse("{\"url\":\"https://example.com\",\"correlationId\":\"c-2\"}").RootElement.Clone());

        var reply = Assert.Single(_transport.Sent);
        Assert.Equal("browser:openExternal:error", reply.GetProperty("type").GetString());
        Assert.DoesNotContain("no browser", reply.GetRawText());
    }
}
