using System.Text.Json;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// "Start agent" from a phone (docs/design/web-client/DESIGN.md): reading a host's backlog is an observe read, and
/// queueing an agent session (<c>backlog:add</c>) is the Start agents scope's alone — off until the user turns it on
/// for the device — on this computer and on a remote host alike. The device names a project KEY and nothing that
/// would choose a place or a desktop; every other backlog write stays off every list.
/// </summary>
public sealed class AgentStartGateTests
{
    private static readonly string[] Phone = [DeviceGate.Observe, DeviceGate.Respond];
    private static readonly string[] Starter = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Agents];
    private static readonly string[] Everything = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve, DeviceGate.Terminal, DeviceGate.Agents];
    private const string Route = "host:me@box:22";
    private static JsonElement P(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void StartingAnAgent_IsTheStartAgentsScopesAlone_HereAndOnARemoteHost()
    {
        var local = P(new { project = "repo:/w/web", agent = "claude", prompt = "fix it", priority = "urgent" });
        var remote = P(new { project = "origin:github.com/acme/web", agent = "agy", sessionManagerId = Route });
        foreach (var payload in new[] { local, remote })
        {
            Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "backlog:add", payload));
            Assert.Equal("scope", DeviceGate.Refuse(Phone, "backlog:add", payload));
            // Full terminal is not Start agents: each is granted on its own.
            Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal, DeviceGate.Approve], "backlog:add", payload));
            Assert.Null(DeviceGate.Refuse(Starter, "backlog:add", payload));
        }
        Assert.True(WebHost.Gate.Allows("backlog:add"));
        Assert.True(DeviceGate.MaySend("backlog:add:result"));
        Assert.True(DeviceGate.MaySend("backlog:add:error"));
        // Beside starting an agent: running again, or stopping, a program the user already hooked up (addon:switch), and
        // what concerns work that waits: its order, its plan and its start.
        Assert.Equal(["addon:switch", "backlog:add", "backlog:hold", "backlog:planNow", "backlog:reopen", "backlog:start", "plan:move", "proof:sendBack", "service:restart", "service:start", "service:stop"], DeviceGate.Scopes[DeviceGate.Agents].Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FilesWithNewWork_NeedTheFilesScopeToo()
    {
        var work = P(new { project = "repo:/w/web", files = new[] { new { uploadId = "u1" } } });
        Assert.Equal("scope", DeviceGate.Refuse(Starter, "backlog:add", work));
        Assert.Null(DeviceGate.Refuse([.. Starter, DeviceGate.Files], "backlog:add", work));
    }

    [Fact]
    public void TheQueue_IsAnObserveRead_AndItsPushesReachTheDevice()
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], "backlog:list", P(new { project = "repo:/w/web", sessionManagerId = Route })));
        Assert.True(DeviceGate.MaySend("backlog:list:result"));
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], "backlog:branches", P(new { project = "repo:/w/web", sessionManagerId = Route })));
        Assert.True(DeviceGate.MaySend("backlog:branches:result"));
        foreach (var push in new[] { "backlog:changed", "backlog:removed", "backlog:state" })
        {
            Assert.True(DeviceGate.Pushes.Contains(push));
            Assert.True(DeviceGate.MaySend(push));
        }
    }

    [Fact]
    public void Proof_IsLookedAtAndAcceptedByAnyPhone_ButSendingItBackStartsAnAgent()
    {
        var at = P(new { hostKey = "local", id = "bl_0a1b2c" });
        foreach (var read in new[] { "proof:list", "proof:read" }) Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], read, at));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "proof:accept", at));
        Assert.Null(DeviceGate.Refuse(Phone, "proof:accept", at));
        Assert.Equal("scope", DeviceGate.Refuse(Phone, "proof:sendBack", at));
        // It spends the user's accounts at other companies, and is asked for at the computer.
        Assert.NotNull(DeviceGate.Refuse(DeviceGate.Scopes.Keys.ToArray(), "proof:write", at));
        Assert.Null(DeviceGate.Refuse(Starter, "proof:sendBack", at));
        Assert.True(DeviceGate.MaySend("proof:changed"));
        // A file's bytes go to the device that asked, and to no other.
        Assert.True(DeviceGate.IsPrivateReply("proof:read:result"));
    }

    [Theory]
    [InlineData("plan:overview")]
    [InlineData("plan:attention")]
    [InlineData("plan:work")]
    [InlineData("plan:machines")]
    [InlineData("plan:accounts")]
    [InlineData("plan:backlog")]
    [InlineData("plan:fit")]
    public void ThePlan_IsAnObserveRead(string type)
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], type, P(new { hostKey = "local", project = "repo:/w/web" })));
        Assert.True(DeviceGate.MaySend(type + ":result"));
    }

    [Theory]
    [InlineData("goal:list")]
    [InlineData("goal:history")]
    public void TheUsersGoals_AreAnObserveRead(string type)
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], type, P(new { id = "g1" })));
        Assert.True(DeviceGate.MaySend(type + ":result"));
    }

    /// <summary>The user sets goals in the window on their computer. No permission a device can be given changes one.</summary>
    [Theory]
    [InlineData("goal:create")]
    [InlineData("goal:edit")]
    [InlineData("goal:delete")]
    [InlineData("goal:restore")]
    [InlineData("goal:link")]
    [InlineData("goal:unlink")]
    [InlineData("goal:take")]
    [InlineData("goal:refuse")]
    [InlineData("goal:merge")]
    [InlineData("piece:correct")]
    public void NoDeviceChangesAGoal(string type)
    {
        Assert.NotNull(DeviceGate.Refuse([.. DeviceGate.Scopes.Keys], type, P(new { hostKey = "local", id = "g1", revision = 1 })));
        Assert.False(WebHost.Gate.Allows(type));
        Assert.False(DeviceGate.MaySend(type + ":result"));
    }

    /// <summary>What the page "Next days" sends to move an item, and to undo that.</summary>
    [Theory]
    [InlineData("""{"correlationId":"c1","hostKey":"local","id":"b","beforeId":"a","order":"o1"}""")]
    [InlineData("""{"correlationId":"c1","hostKey":"me@box:22","id":"b","position":"top","priority":"urgent","order":"o1"}""")]
    [InlineData("""{"correlationId":"c1","hostKey":"local","id":"b","priority":"normal","rank":2000,"from":{"priority":"normal","rank":500}}""")]
    public void MovingWaitingWork_AndUndoingIt_IsTheStartAgentsScopesAlone(string json)
    {
        var payload = JsonDocument.Parse(json).RootElement;
        Assert.Null(DeviceGate.Refuse(Starter, "plan:move", payload));
        Assert.Equal("scope", DeviceGate.Refuse(Phone, "plan:move", payload));
        Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal, DeviceGate.Approve, DeviceGate.Files, DeviceGate.Chats], "plan:move", payload));
        Assert.True(DeviceGate.MaySend("plan:move:result"));
        Assert.True(DeviceGate.MaySend("plan:move:error"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"hostKey":"local","id":"b","position":"top","order":"o1","project":"repo:/w/web"}""")]
    [InlineData("""{"hostKey":"local","id":"b","position":"top","order":"o1","sessionManagerId":"host:me@box:22"}""")]
    [InlineData("""{"hostKey":"local","id":"b","position":"top","order":"o1","force":null}""")]
    [InlineData("""{"hostKey":"local","id":"b","position":"top","order":"o1","Order":"o2"}""")]
    [InlineData("""{"hostKey":"local","id":"b","priority":"normal","rank":1,"from":{"priority":"normal","rank":2,"state":"queued"}}""")]
    [InlineData("""{"hostKey":"local","id":"b","priority":"normal","rank":1,"from":"top"}""")]
    public void AMoveThatCarriesAnythingElse_IsRefused(string json) =>
        Assert.Equal("agents", DeviceGate.Refuse(Starter, "plan:move", JsonDocument.Parse(json).RootElement));

    /// <summary>
    /// A path would make the session server record a new project wherever it points, and a name may be another
    /// project's: the device names the key <c>project:list</c> gave it. No folder, desktop, estimate or source.
    /// </summary>
    [Theory]
    [InlineData("""{"agent":"claude"}""")]
    [InlineData("""{"project":"/etc","agent":"claude"}""")]
    [InlineData("""{"project":"C:\\Windows","agent":"claude"}""")]
    [InlineData("""{"project":"~/src","agent":"claude"}""")]
    [InlineData("""{"project":"web","agent":"claude"}""")]
    [InlineData("""{"project":42}""")]
    [InlineData("""{"project":"repo:/w/web","cwd":"/work"}""")]
    [InlineData("""{"project":"repo:/w/web","desktop":"Desktop 1"}""")]
    [InlineData("""{"project":"repo:/w/web","estimate":{"cores":64}}""")]
    [InlineData("""{"project":"repo:/w/web","source":{"kind":"worktrack"}}""")]
    [InlineData("""{"project":"repo:/w/web","settlesBranches":true}""")]
    public void AStartThatNamesMoreThanAProjectKey_IsRefused(string json)
    {
        Assert.Equal("agents", DeviceGate.Refuse(Starter, "backlog:add", JsonDocument.Parse(json).RootElement));
    }

    [Theory]
    [InlineData("backlog:planNow")]
    [InlineData("backlog:start")]
    [InlineData("backlog:hold")]
    [InlineData("backlog:reopen")]
    public void PlanningAndStartingWhatIsInTheBacklog_IsTheSameScopes(string type)
    {
        var payload = P(new { sessionManagerId = Route, id = "bl_1", revision = 1, correlationId = "c" });
        Assert.Null(DeviceGate.Refuse(Starter, type, payload));
        Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Terminal, DeviceGate.Approve], type, payload));
        Assert.Equal("agents", DeviceGate.Refuse(Starter, type, P(new { id = "bl_1", window = true })));
        Assert.True(DeviceGate.MaySend(type + ":result"));
    }

    [Theory]
    [InlineData("backlog:finish")]
    [InlineData("backlog:planSettings")]
    [InlineData("backlog:setPlan")]
    [InlineData("backlog:remove")]
    [InlineData("backlog:retry")]
    [InlineData("backlog:reorder")]
    [InlineData("backlog:update")]
    [InlineData("backlog:pause")]
    [InlineData("backlog:limit")]
    [InlineData("backlog:resume")]
    [InlineData("backlog:clear")]
    [InlineData("backlog:choseHost")]
    [InlineData("backlog:listSources")]
    [InlineData("backlog:addSource")]
    [InlineData("backlog:removeSource")]
    [InlineData("backlog:sources")]
    [InlineData("backlog:mergeBranch")]
    [InlineData("backlog:settleBranches")]
    [InlineData("backlog:dropBranch")]
    public void EveryOtherBacklogWrite_IsOnNoList(string type)
    {
        Assert.NotNull(DeviceGate.Refuse(Everything, type, P(new { id = "bl_1", project = "repo:/w/web" })));
        Assert.False(WebHost.Gate.Allows(type));
    }

    [Fact]
    public void TheScope_IsKnown_SoADeviceRowKeepsIt()
    {
        Assert.Equal([DeviceGate.Observe, DeviceGate.Agents], DeviceGate.Known([DeviceGate.Observe, DeviceGate.Agents, "bogus"]));
    }
}
