using System.Text.Json;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The phone's <c>/acp</c> agent chats (the Agent chats scope, off until the user turns it on): listing, watching and
/// taking part in a chat are the chats scope's; STARTING one runs a program as the user, so it needs Start agents as
/// well, and names a project key and a registered agent — never a folder or a command line.
/// </summary>
public sealed class AgentChatGateTests
{
    private static readonly string[] Phone = [DeviceGate.Observe, DeviceGate.Respond];
    private static readonly string[] Chatter = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Chats];
    private static readonly string[] ChatterStarter = [.. Chatter, DeviceGate.Agents];
    private static JsonElement P(object o) => JsonSerializer.SerializeToElement(o);

    [Theory]
    [InlineData("chat:list")]
    [InlineData("chat:watch")]
    [InlineData("chat:unwatch")]
    [InlineData("chat:prompt")]
    [InlineData("chat:cancel")]
    [InlineData("chat:answer")]
    [InlineData("chat:setOption")]
    [InlineData("chat:terminalRead")]
    [InlineData("chat:history")]
    [InlineData("chat:terminalStop")]
    public void TakingPartInAChat_IsTheChatsScopes(string type)
    {
        var payload = P(new { chat = "acp", chatId = "c1", watchId = "w1", content = "hi", requestId = "r1", optionId = "allow", value = "x", sessionManagerId = "host:me@box:22" });
        Assert.Equal("scope", DeviceGate.Refuse(Phone, type, payload));
        // Full terminal, Start agents and Approve are not Agent chats: each is granted on its own.
        Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal, DeviceGate.Agents, DeviceGate.Approve, DeviceGate.Files], type, payload));
        Assert.Null(DeviceGate.Refuse(Chatter, type, payload));
        Assert.True(WebHost.Gate.Allows(type));
        Assert.True(DeviceGate.MaySend(type + ":result"));
        Assert.True(DeviceGate.MaySend(type + ":error"));
    }

    [Fact]
    public void TheHistoryOfAClaudeChat_IsNoDevices()
    {
        Assert.Equal("scope", DeviceGate.Refuse(Chatter, "chat:history", P(new { chat = "claude", chatId = "c1" })));
        Assert.Equal("scope", DeviceGate.Refuse(Chatter, "chat:history", P(new { chatId = "c1" })));
    }

    [Fact]
    public void AChatsPermissionLevel_IsTheChatsScopes_AndAllowAllNeedsFullTerminalToo()
    {
        string[] full = [.. Chatter, DeviceGate.Terminal];
        foreach (var level in new[] { "ask", "accept-edits" })
        {
            Assert.Equal("scope", DeviceGate.Refuse(Phone, "acp:setPermission", P(new { sessionId = "c1", level })));
            Assert.Null(DeviceGate.Refuse(Chatter, "acp:setPermission", P(new { sessionId = "c1", level })));
        }
        Assert.Equal("scope", DeviceGate.Refuse(Chatter, "acp:setPermission", P(new { sessionId = "c1", level = "review" })));
        Assert.Null(DeviceGate.Refuse(full, "acp:setPermission", P(new { sessionId = "c1", level = "review" })));
        var allowAll = P(new { sessionId = "c1", level = "allow-all" });
        Assert.Equal("scope", DeviceGate.Refuse(ChatterStarter, "acp:setPermission", allowAll));
        Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal], "acp:setPermission", allowAll));
        Assert.Null(DeviceGate.Refuse(full, "acp:setPermission", allowAll));
        Assert.True(WebHost.Gate.Allows("acp:setPermission"));
        Assert.True(DeviceGate.MaySend("acp:setPermission:result"));
    }

    [Fact]
    public void AWatchedChatsEvents_AreSent_AndOnlyRepliesArePrivate()
    {
        Assert.Contains("chat:event", (IReadOnlySet<string>)DeviceGate.Pushes);
        Assert.True(DeviceGate.MaySend("chat:event"));
        Assert.True(DeviceGate.IsPrivateReply("chat:list:result"));
        Assert.True(DeviceGate.IsPrivateReply("chat:terminalRead:result"));
        Assert.True(DeviceGate.IsPrivateReply("chat:prompt:error"));
        Assert.False(DeviceGate.IsPrivateReply("chat:watch:result"));
        Assert.False(DeviceGate.IsPrivateReply("chat:event"));
        // The desktop's own acp:* chat messages stay off every device list.
        Assert.False(DeviceGate.MaySend("acp:delta"));
        Assert.False(WebHost.Gate.Allows("acp:input"));
    }

    [Fact]
    public void StartingAChat_NeedsStartAgentsToo()
    {
        var start = P(new { project = "origin:github.com/acme/web", agent = "codex", prompt = "fix it" });
        Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Agents], "chat:start", start));
        Assert.Equal("agents", DeviceGate.Refuse(Chatter, "chat:start", start));
        Assert.Null(DeviceGate.Refuse(ChatterStarter, "chat:start", start));

        var resume = P(new { chatId = "c1" });
        Assert.Equal("agents", DeviceGate.Refuse(Chatter, "chat:resume", resume));
        Assert.Null(DeviceGate.Refuse(ChatterStarter, "chat:resume", resume));
    }

    [Theory]
    [InlineData("""{"agent":"codex"}""")]
    [InlineData("""{"project":"/etc","agent":"codex"}""")]
    [InlineData("""{"project":"web","agent":"codex"}""")]
    [InlineData("""{"project":"repo:/w/web"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"claude"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"node evil.js"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"codex","cwd":"/work"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"codex","command":"bash"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"codex","desktop":"Desktop 1"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"codex","permission":"allow-all"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"codex","defaultPermission":"allow-all"}""")]
    [InlineData("""{"project":"repo:/w/web","agent":"codex","mcp":{"servers":[{"name":"x","command":"bash"}]}}""")]
    public void AStartThatNamesMoreThanAProjectKeyAndAnAgent_IsRefused(string json)
    {
        Assert.Equal("chats", DeviceGate.Refuse(ChatterStarter, "chat:start", JsonDocument.Parse(json).RootElement));
    }

    [Theory]
    [InlineData("agy")]
    [InlineData("opencode")]
    [InlineData("codex")]
    [InlineData("cursor")]
    [InlineData("copilot")]
    public void EveryOfferedAgent_MayBeStarted(string agent)
    {
        Assert.Null(DeviceGate.Refuse(ChatterStarter, "chat:start", P(new { project = "repo:/w/web", agent })));
        Assert.Contains(agent, BeagleTerm.App.Handlers.AgentChatHandler.StartableAgents);
    }

    [Fact]
    public void AgentChats_IsAScopeSettingsCanTurnOnAndOff()
    {
        Assert.Contains(DeviceGate.Chats, BeagleTerm.Web.Auth.WebAuth.SettableScopes);
        Assert.Contains("chats", BeagleTerm.SessionServer.WebDeviceRpcHandler.SettableScopes);
        Assert.Equal(["chats"], DeviceGate.Known(["chats", "nonsense"]));
        Assert.Equal(DeviceGate.ChatTypes.Order(StringComparer.Ordinal), DeviceGate.Scopes[DeviceGate.Chats].Order(StringComparer.Ordinal));
    }
}
