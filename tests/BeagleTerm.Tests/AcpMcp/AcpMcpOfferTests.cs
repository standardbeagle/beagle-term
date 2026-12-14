using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using Xunit;

namespace BeagleTerm.Tests.AcpMcp;

/// <summary>
/// What an <c>/acp</c> agent is offered as MCP servers (<see cref="AcpMcpOffer"/>, <see cref="AcpMcpServers"/>):
/// BeagleTerm's own server as the chat, the user's from Settings with their secrets resolved on the host, and
/// the capability filter. Pure: no agent, no daemon. (Not in a <c>.Acp.</c> namespace: the fast gate excludes it.)
/// </summary>
public sealed class AcpMcpOfferTests : IDisposable
{
    private readonly string _tools = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "acp-mcp-" + Guid.NewGuid().ToString("N"));

    public AcpMcpOfferTests()
    {
        Directory.CreateDirectory(_tools);
        File.WriteAllText(Path.Combine(_tools, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl"), "");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tools, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static SecretLeaseCache Secrets(params (string Name, string Value)[] held)
    {
        var cache = new SecretLeaseCache();
        cache.Lease(held.Select(h => new SecretLease(h.Name, [], h.Value, SecretDelivery.OnRequest, DateTimeOffset.UtcNow.AddHours(1))), replace: true);
        return cache;
    }

    private AcpMcpOffer.Result Build(JsonElement? mcp, SecretLeaseCache? secrets = null, Func<string, string?>? env = null,
        Func<string>? token = null, string? tools = null) =>
        AcpMcpOffer.Build("acp-chat-1", mcp, token ?? (() => "tok-123"), tools ?? _tools, secrets ?? new SecretLeaseCache(),
            env ?? (_ => null), daemonSocket: "/run/beagle/session-server.sock");

    [Fact]
    public void BeagleTermServer_IsOfferedByDefault_AsStdio_ActingAsTheChat()
    {
        var offer = Build(null);

        var own = Assert.Single(offer.Servers);
        Assert.Equal(AcpMcpOffer.BeagleTermServerName, own.Name);
        Assert.Equal(AcpMcpTransport.Stdio, own.Transport);
        Assert.True(Path.IsPathRooted(own.Command), "the spec asks for an absolute command path");
        Assert.Equal(new[] { "mcp" }, own.Args);
        Assert.Contains(new AcpNameValue("BEAGLE_PROCESS_ID", "acp-chat-1"), own.Env);
        Assert.Contains(new AcpNameValue(ProcessTokens.EnvVar, "tok-123"), own.Env);
        Assert.Contains(new AcpNameValue("BEAGLE_DAEMON_SOCKET", "/run/beagle/session-server.sock"), own.Env);
        Assert.Empty(offer.Withheld);
    }

    [Theory]
    [InlineData("off")]
    [InlineData(" OFF ")]
    public void BeagleTermServer_IsOff_WithTheAgentPluginSwitch(string value)
    {
        var minted = false;
        var offer = Build(null, env: n => n == "BEAGLE_AGENT_PLUGIN" ? value : null, token: () => { minted = true; return "t"; });
        Assert.Empty(offer.Servers);
        Assert.False(minted, "a chat offered no BeagleTerm server is minted no identity");
    }

    [Fact]
    public void BeagleTermServer_IsOff_WithTheSettingsSwitch_OrWithoutBeaglectl()
    {
        var minted = 0;
        Assert.Empty(Build(Json("""{"beagleterm": false}"""), token: () => { minted++; return "t"; }).Servers);
        Assert.Empty(Build(null, tools: Path.Combine(_tools, "missing"), token: () => { minted++; return "t"; }).Servers);
        Assert.Equal(0, minted);
    }

    [Fact]
    public void UserStdioServer_GetsItsSecretsFromTheHost_ByName()
    {
        var offer = Build(Json("""
            {"servers": [{"name": "github", "type": "stdio", "command": "/usr/bin/gh-mcp", "args": ["--stdio"], "secrets": ["GITHUB_TOKEN"]}]}
            """), Secrets(("GITHUB_TOKEN", "ghp-value")));

        var user = offer.Servers.Single(s => s.Name == "github");
        Assert.Equal("/usr/bin/gh-mcp", user.Command);
        Assert.Equal(new[] { "--stdio" }, user.Args);
        Assert.Equal(new[] { new AcpNameValue("GITHUB_TOKEN", "ghp-value") }, user.Env);
    }

    [Fact]
    public void UserServer_WhoseSecretTheHostDoesNotHold_IsWithheld_NamingTheSecretNotAValue()
    {
        var offer = Build(Json("""
            {"servers": [
              {"name": "github", "command": "/usr/bin/gh-mcp", "secrets": ["GITHUB_TOKEN", "OTHER"]},
              {"name": "docs", "type": "http", "url": "https://mcp.example/docs", "headers": [{"name": "Authorization", "secret": "DOCS_KEY", "prefix": "Bearer "}]}
            ]}
            """), Secrets(("OTHER", "other-value")));

        Assert.DoesNotContain(offer.Servers, s => s.Name is "github" or "docs");
        Assert.Contains(offer.Withheld, w => w.Name == "github" && w.Reason == "secret-not-held: GITHUB_TOKEN");
        Assert.Contains(offer.Withheld, w => w.Name == "docs" && w.Reason == "secret-not-held: DOCS_KEY");
        Assert.DoesNotContain(offer.Withheld, w => w.Reason.Contains("other-value"));
    }

    [Fact]
    public void UserHttpServer_HeaderValueIsThePrefixAndTheSecret()
    {
        var offer = Build(Json("""
            {"servers": [{"name": "docs", "type": "http", "url": "https://mcp.example/docs",
              "headers": [{"name": "Authorization", "secret": "DOCS_KEY", "prefix": "Bearer "}]}]}
            """), Secrets(("DOCS_KEY", "k-1")));

        var docs = offer.Servers.Single(s => s.Name == "docs");
        Assert.Equal(AcpMcpTransport.Http, docs.Transport);
        Assert.Equal("https://mcp.example/docs", docs.Url);
        Assert.Equal(new[] { new AcpNameValue("Authorization", "Bearer k-1") }, docs.Headers);
    }

    [Theory]
    [InlineData("""{"servers": [{"name": "beagleterm", "command": "/x"}]}""")]
    [InlineData("""{"servers": [{"name": "a", "command": "/x"}, {"name": "A", "command": "/y"}]}""")]
    [InlineData("""{"servers": [{"name": "a", "type": "websocket", "url": "https://x"}]}""")]
    [InlineData("""{"servers": [{"name": "a", "type": "http", "url": "file:///etc/passwd"}]}""")]
    [InlineData("""{"servers": [{"name": "a"}]}""")]
    [InlineData("""{"servers": [{"name": "has space", "command": "/x"}]}""")]
    [InlineData("""{"servers": [{"name": "a", "command": "/x", "secrets": ["not a name"]}]}""")]
    [InlineData("""{"servers": [{"name": "a", "type": "http", "url": "https://x", "headers": [{"name": "Authorization", "value": "literal"}]}]}""")]
    [InlineData("""{"servers": {}}""")]
    public void MalformedUserServers_AreRefused(string mcp)
    {
        Assert.Throws<ArgumentException>(() => Build(Json(mcp)));
    }

    [Fact]
    public void ForAgent_SendsStdioToEveryAgent_AndHttpOrSseOnlyWhereAdvertised()
    {
        AcpMcpServer[] servers =
        [
            new("beagleterm", AcpMcpTransport.Stdio) { Command = "/b" },
            new("docs", AcpMcpTransport.Http) { Url = "https://x" },
            new("old", AcpMcpTransport.Sse) { Url = "https://y" },
        ];

        var none = AcpMcpServers.ForAgent(servers, AcpMcpCapabilities.From(Json("""{"agentCapabilities": {"loadSession": true}}""")));
        Assert.Equal(new[] { "beagleterm" }, none.Offered.Select(s => s.Name));
        Assert.Equal(new[] { "docs", "old" }, none.Withheld.Select(w => w.Name));
        Assert.All(none.Withheld, w => Assert.Equal(AcpMcpServers.TransportUnsupported, w.Reason));

        var http = AcpMcpServers.ForAgent(servers, AcpMcpCapabilities.From(Json("""{"agentCapabilities": {"mcpCapabilities": {"http": true}}}""")));
        Assert.Equal(new[] { "beagleterm", "docs" }, http.Offered.Select(s => s.Name));
        Assert.Equal(new[] { "old" }, http.Withheld.Select(w => w.Name));
    }

    [Fact]
    public void Wire_IsTheSpecsShape()
    {
        var stdio = JsonSerializer.SerializeToElement(AcpMcpServers.Wire(new AcpMcpServer("b", AcpMcpTransport.Stdio)
        { Command = "/b", Args = ["mcp"], Env = [new("K", "V")] }));
        Assert.False(stdio.TryGetProperty("type", out _), "stdio is the default and carries no type");
        Assert.Equal("/b", stdio.GetProperty("command").GetString());
        Assert.Equal("K", stdio.GetProperty("env")[0].GetProperty("name").GetString());
        Assert.Equal("V", stdio.GetProperty("env")[0].GetProperty("value").GetString());

        var http = JsonSerializer.SerializeToElement(AcpMcpServers.Wire(new AcpMcpServer("d", AcpMcpTransport.Http)
        { Url = "https://x", Headers = [new("H", "v")] }));
        Assert.Equal("http", http.GetProperty("type").GetString());
        Assert.Equal("H", http.GetProperty("headers")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void Describe_NamesServersOnly_NeverAValue()
    {
        var text = AcpMcpServers.Describe([new AcpMcpServer("b", AcpMcpTransport.Stdio)
            { Command = "/secret/path", Env = [new(ProcessTokens.EnvVar, "tok-value")] }]);
        Assert.Equal("b (stdio)", text);
        Assert.DoesNotContain("tok-value", new AcpMcpServer("b", AcpMcpTransport.Stdio) { Env = [new("T", "tok-value")] }.ToString());
    }
}
