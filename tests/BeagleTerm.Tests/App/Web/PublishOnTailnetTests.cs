using System.Net;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>"Publish on my tailnet": <c>tailscale serve</c> replaces what a port was used for, so it runs only for a port that is free.</summary>
public sealed class PublishOnTailnetTests
{
    private sealed class Page : IMessageTransport
    {
        public List<string> Sent { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Sent.Add(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private const string Dns = "box.example.ts.net";
    private readonly List<string> _changes = [];

    private static string Share(string proxy, string name = Dns, int https = 8443) =>
        $$$"""{"TCP":{"{{{https}}}":{"HTTPS":true}},"Web":{"{{{name}}}:{{{https}}}":{"Handlers":{"/":{"Proxy":"{{{proxy}}}"}} }} }""";

    private Task<string?> PublishAsync(string? shares, int serveExit = 0, params string[] listeners) =>
        new TailscaleCli((_, args, _, _) =>
        {
            if (args is ["serve", "status", "--json"]) return Task.FromResult<(int, string)?>(shares is null ? (1, "") : (0, shares));
            _changes.Add(string.Join(' ', args));
            return Task.FromResult<(int, string)?>((serveExit, ""));
        }, "tailscale", () => listeners.Select(IPEndPoint.Parse)).PublishAsync(Dns, 5290, default);

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("other port")]
    [InlineData("other name")]
    public async Task AFreePort_IsShared(string shares)
    {
        if (shares == "other port") shares = Share("http://127.0.0.1:3000", https: 9443);
        else if (shares == "other name") shares = Share("http://127.0.0.1:3000", "earlier.example.ts.net");
        Assert.Null(await PublishAsync(shares));
        Assert.Equal(["serve --bg --https=8443 http://127.0.0.1:5290"], _changes);
    }

    [Fact]
    public async Task OurOwnShare_NeedsNothing()
    {
        Assert.Null(await PublishAsync(Share("http://127.0.0.1:5290")));
        Assert.Empty(_changes);
    }

    [Theory]
    [InlineData("""{"TCP":{"8443":{"TCPForward":"127.0.0.1:3000"}}}""")]
    [InlineData("""{"Foreground":{"a":{"TCP":{"8443":{"HTTPS":true}}}}}""")]
    [InlineData("another program's page")]
    public async Task APortThatIsSharedForSomethingElse_IsRefusedAndStays(string shares)
    {
        if (!shares.StartsWith('{')) shares = Share("http://127.0.0.1:3000");
        var problem = await PublishAsync(shares);
        Assert.Contains("Port 8443", problem);
        Assert.Contains("already used for something else", problem);
        Assert.Empty(_changes);
    }

    [Fact]
    public async Task WhenTailscaleDoesNotSayWhatItShares_NothingChanges()
    {
        Assert.Contains("did not say", await PublishAsync(null));
        Assert.Empty(_changes);
    }

    [Theory]
    [InlineData("100.64.0.2:8443", true)]
    [InlineData("[::ffff:100.64.0.2]:8443", true)]
    [InlineData("[fd7a:115c:a1e0::1]:8443", true)]
    [InlineData("100.64.0.2:8446", false)]
    [InlineData("127.0.0.1:8443", false)]
    [InlineData("100.128.0.1:8443", false)]
    public async Task APortThatAnotherProgramHasOnTheTailnetAddress_IsRefused(string listener, bool refused)
    {
        Assert.Equal(refused, await PublishAsync("null", 0, listener) is { } problem && problem.Contains("Another program"));
        Assert.Equal(refused ? 0 : 1, _changes.Count);
    }

    [Fact]
    public async Task TailscalesOwnListener_ForAShareUnderAnEarlierName_IsNoOtherProgram()
    {
        Assert.Null(await PublishAsync(Share("http://127.0.0.1:5290", "earlier.example.ts.net"), 0, "100.64.0.2:8443"));
        Assert.Single(_changes);
    }

    [Fact]
    public async Task AShareThatFails_IsSaid() => Assert.Contains("did not succeed", await PublishAsync("null", serveExit: 1));

    /// <summary>A real process, because Tailscale says it on stderr.</summary>
    [Fact]
    public async Task AUserWhoMayNotShare_IsToldWhatToRun()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = TestTempDir.Create("notallowed");
        var fake = Path.Combine(dir.Path, "tailscale");
        await File.WriteAllTextAsync(fake, """
            #!/bin/sh
            if [ "$2" = status ]; then echo null; exit 0; fi
            echo "sending serve config: Access denied: serve config denied" >&2
            exit 1
            """);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var problem = await new TailscaleCli(executable: fake, listeners: () => []).PublishAsync(Dns, 5290, default);
        Assert.Equal(TailscaleCli.NotAllowed, problem);
        Assert.Equal(OperatingSystem.IsLinux(), problem!.Contains("sudo tailscale set --operator=$USER"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5290", Dns, true)]
    [InlineData("http://127.0.0.1:3000", Dns, false)]
    [InlineData("http://127.0.0.1:5290", "earlier.example.ts.net", false)]
    [InlineData(null, Dns, false)]
    public async Task AShareWithoutAWebHost_IsSaidInSettings(string? proxy, string sharedAs, bool unanswered)
    {
        using var dir = TestTempDir.Create("unanswered");
        using var store = TempStore.Create();
        var tailscale = new TailscaleCli((_, args, _, _) => Task.FromResult<(int, string)?>(string.Join(' ', args) switch
        {
            "status --json" => (0, $$$"""{"BackendState":"Running","Self":{"DNSName":"{{{Dns}}}."}}"""),
            "serve status --json" => (0, proxy is null ? "null" : Share(proxy, sharedAs)),
            var other => throw new InvalidOperationException(other),
        }), "tailscale");
        var page = new Page();
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new RemoteAccessMessageHandler(new MessageSender(page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), store,
            tailscale, new WebHostControl(Path.Combine(dir.Path, "web.json"), Path.Combine(dir.Path, "web.sock"))).Register((t, h) => routes[t] = h);
        await routes["remote:status"](JsonSerializer.SerializeToElement(new { correlationId = "c1" }));
        using var reply = JsonDocument.Parse(Assert.Single(page.Sent));
        var said = reply.RootElement.GetProperty("payload").GetProperty("tailscale");
        Assert.Equal(unanswered, said.GetProperty("unanswered").GetBoolean());
        Assert.False(said.GetProperty("serving").GetBoolean());
    }
}
