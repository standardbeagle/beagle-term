using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Browser;
using BeagleTerm.App.ClaudeAccounts;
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
    private readonly MessageSender _sender;
    private readonly List<string> _launched = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public BrowserOpenExternalTests()
    {
        var sender = _sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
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
    [InlineData(null, "https://example.com/", null)]
    [InlineData("\"\"", "https://example.com/", null)]
    [InlineData("\"chrome|../evil\"", "https://example.com/", null)]
    [InlineData("\"chrome|Profile 3\"", "https://example.com/", "chrome|Profile 3|https://example.com/")]
    [InlineData("\"chrome|Profile 3\"", "mailto:a@example.com", null)]
    public async Task AWebPage_OpensInTheChosenProfile_AndAnythingElseWhereTheSystemSays(string? stored, string url, string? inProfile)
    {
        var browsers = new Browsers();
        UseProfile(stored, browsers);

        var reply = await OpenAsync(JsonSerializer.Serialize(url));

        Assert.Equal("browser:openExternal:result", reply.GetProperty("type").GetString());
        Assert.Equal(inProfile is null ? [] : new[] { inProfile }, browsers.Opened);
        Assert.Equal(inProfile is null ? new[] { url } : [], _launched);
    }

    [Theory]
    [InlineData("\"chrome|Profile 9\"")]
    [InlineData("\"edge|Default\"")]
    public async Task AProfileThatIsGone_OpensNothing_AndSaysSo(string stored)
    {
        var browsers = new Browsers();
        UseProfile(stored, browsers);

        var reply = await OpenAsync("\"https://example.com/\"");

        Assert.Equal("browser:openExternal:error", reply.GetProperty("type").GetString());
        Assert.Contains("not on this computer", reply.GetProperty("payload").ToString());
        Assert.Empty(browsers.Opened);
        Assert.Empty(_launched);
    }

    [Fact]
    public async Task TheProfilesToChoose_AreNamedWithTheirBrowser()
    {
        UseProfile(null, new Browsers());

        await _routes["browser:profiles"](JsonDocument.Parse("{\"correlationId\":\"c-3\"}").RootElement.Clone());

        var profiles = Assert.Single(_transport.Sent).GetProperty("payload").GetProperty("profiles");
        Assert.Equal(["chrome|Default Chrome Home", "chrome|Profile 3 Chrome Work"], profiles.EnumerateArray()
            .Select(p => $"{p.GetProperty("value")} {p.GetProperty("browser")} {p.GetProperty("name")}"));
    }

    private void UseProfile(string? stored, IProfileBrowsers browsers) =>
        new BrowserMessageHandler(_sender, _hub, url => _launched.Add(url), new LinkBrowserProfile(() => stored, browsers))
            .Register((type, fn) => _routes[type] = fn);

    private sealed class Browsers : IProfileBrowsers
    {
        public List<string> Opened { get; } = [];
        public IReadOnlyList<ProfileBrowser> Installed() => [new("chrome", "Chrome", "chrome", "data")];
        public IReadOnlyList<BrowserProfile> Profiles(ProfileBrowser browser) => [new("Default", "Home"), new("Profile 3", "Work")];
        public string NewProfileDir(ProfileBrowser browser) => throw new NotSupportedException();
        public void Open(ProfileBrowser browser, string profileDir, string url) => Opened.Add($"{browser.Id}|{profileDir}|{url}");
        public void OpenDefault(string url) => throw new NotSupportedException();
        public TimeSpan? Idle() => null;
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

    [Theory]
    [InlineData("mailto:a@example.com", "mailto:a@example.com")]
    [InlineData("MAILTO:a@example.com,b@example.com?Subject=Hi%20there&cc=c@example.com", "mailto:a@example.com,b@example.com?subject=Hi%20there&cc=c@example.com")]
    [InlineData("mailto:a@example.com?attach=/etc/hosts&attachment=x&body=ok", "mailto:a@example.com?body=ok")]
    [InlineData("mailto:a@example.com?body=x\" --attach y", "mailto:a@example.com?body=x%22%20--attach%20y")]
    [InlineData("mailto:a%2Cb@example.com?subject=x%0D%0ABcc:c@example.com&body=1%0D%0A2", "mailto:a%2Cb@example.com?body=1%0D%0A2")]
    [InlineData("mailto:a@example.com?body=1%0D%0A%092", "mailto:a@example.com?body=1%0D%0A%092")]
    [InlineData("mailto:a@example.com?subject=s&body=1%002", "mailto:a@example.com?subject=s")]
    [InlineData("mailto:a@example.com?subject=s&body=1%1B%5B2", "mailto:a@example.com?subject=s")]
    [InlineData("tel:+1(555)010-0000", "tel:+1(555)010-0000")]
    [InlineData("tel:+1%20555 010;ext=12", "tel:+1555010;ext=12")]
    public async Task AMailOrTelephoneAddress_GoesToTheSystem_AsAnAddressAndADraftOnly(string link, string handed)
    {
        var reply = await OpenAsync(JsonSerializer.Serialize(link));

        Assert.Equal("browser:openExternal:result", reply.GetProperty("type").GetString());
        Assert.Equal(handed, Assert.Single(_launched));
    }

    [Theory]
    [InlineData("mailto:")]
    [InlineData("mailto:?attach=/etc/hosts")]
    [InlineData("mailto:a@example.com%0D%0ABcc:c@example.com")]
    [InlineData("tel:")]
    [InlineData("tel:-x")]
    [InlineData("tel:1 2\n")]
    [InlineData("sms:123")]
    [InlineData("ms-settings:privacy")]
    public async Task AnAddressThatNamesNobody_OrAnotherApp_IsRefused(string link)
    {
        var reply = await OpenAsync(JsonSerializer.Serialize(link));

        Assert.Equal("browser:openExternal:error", reply.GetProperty("type").GetString());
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
