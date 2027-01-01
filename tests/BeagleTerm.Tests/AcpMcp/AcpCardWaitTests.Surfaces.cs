using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.AcpMcp;

/// <summary>
/// A chat owns surfaces as a terminal does (tests/Statewalk/models/checked/answer-on-a-surface.kdl): its agent has a plan
/// approved (<c>surface_ask</c>) and asks several questions in one round (<c>interview_ask</c>).
/// </summary>
public sealed partial class AcpCardWaitTests
{
    private const string Plan = "Approve the plan?";

    private static string Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString()! : "none: " + reply.GetRawText();

    private object PlanOf(string token, string? asWhom = null, string? terminal = null, object? effect = null) => new
    {
        callerToken = token, @as = asWhom, terminal, carrier = "mcp", id = "plan", kind = "markdown", title = Plan,
        data = new { markdown = "1. Move the table" },
        actions = new[] { new { id = "approve", label = "Approve", effect = effect ?? new { type = "event" } } },
    };

    private int WaitOn(string surface, int waitMs = 600_000) =>
        _agent.Send("surface.waitEvent", new { callerToken = _token, surfaceId = surface, waitMs, ack = Array.Empty<string>() });

    private Task<JsonElement> PressAsync(string surface, string action, object? values = null) =>
        _window.RequestAsync("surface.action", new { ownerProcessId = Caller, id = surface, actionId = action, values });

    private async Task<JsonElement[]> SurfacesAsync() =>
        [.. Result(await _window.RequestAsync("surface.list", new { })).GetProperty("surfaces").EnumerateArray()
            .Where(s => s.GetProperty("ownerProcessId").GetString() == Caller)];

    private async Task<JsonElement> ThePostAsync() =>
        Assert.Single(Result(await _window.RequestAsync("post.list", new { })).GetProperty("posts").EnumerateArray());

    [Fact]
    public async Task AChatsPlan_IsApproved_AndTheChatNeedsTheUserMeanwhile()
    {
        Result(await _agent.RequestAsync("surface.post", PlanOf(_token)));
        var waiting = WaitOn("plan");

        Assert.Equal(Plan, await HeardAsync());
        Assert.Equal(ActivityClassifier.NeedsInput, StateInTheLedger());
        Assert.Equal((1, true), await WaitingInTheListAsync());
        var from = (await ThePostAsync()).GetProperty("from");
        Assert.Equal(Caller, from.GetProperty("processId").GetString());
        Assert.Equal("Antigravity chat", from.GetProperty("name").GetString());

        Result(await PressAsync("plan", "approve"));
        var heard = Assert.Single(Result(await _agent.AwaitReplyAsync(waiting)).GetProperty("events").EnumerateArray());
        Assert.Equal("approve", heard.GetProperty("actionId").GetString());
        Assert.Null(await HeardAsync());
        Assert.Equal((0, false), await WaitingInTheListAsync());
    }

    [Fact]
    public async Task AChatsInterview_OfTwoQuestions_IsAnsweredInOneRound()
    {
        Result(await _agent.RequestAsync("surface.post", new
        {
            callerToken = _token, carrier = "mcp", id = "interview", kind = "frame", title = "Two questions",
            data = new
            {
                html = "<p>interview</p>", app = SurfaceRecord.InterviewApp, status = "asking", round = 1,
                questions = new[] { new { id = "db", kind = "text", title = "Which database?" }, new { id = "host", kind = "text", title = "Which host?" } },
            },
        }));
        var waiting = WaitOn("interview");
        Assert.Equal("Two questions", await HeardAsync());

        Result(await PressAsync("interview", "answer", new { round = 1, answers = new { db = "Postgres", host = "basebox" } }));
        var heard = Assert.Single(Result(await _agent.AwaitReplyAsync(waiting)).GetProperty("events").EnumerateArray());
        var answers = heard.GetProperty("values").GetProperty("answers");
        Assert.Equal(("Postgres", "basebox"), (answers.GetProperty("db").GetString(), answers.GetProperty("host").GetString()));
        Assert.Null(await HeardAsync());
    }

    [Fact]
    public async Task NobodyElseActsForTheChat()
    {
        Result(await _agent.RequestAsync("surface.post", PlanOf(_token)));
        var another = Guid.NewGuid().ToString();
        var theirs = AgentChatCallers.Begin(another, "Codex chat", "codex", null);
        try
        {
            await using var other = await DaemonWireClient.ConnectAsync(_server);
            Assert.Equal("no-identity", Reason(await other.RequestAsync("surface.post", new { @as = Caller, id = "x", kind = "markdown", data = new { markdown = "x" } })));
            Assert.Equal("not-you", Reason(await other.RequestAsync("surface.post", PlanOf(theirs, asWhom: Caller))));
            Assert.Equal("not-you", Reason(await other.RequestAsync("surface.waitEvent", new { callerToken = theirs, @as = Caller })));
            Assert.Equal("no-surface", Reason(await other.RequestAsync("surface.update", new { callerToken = theirs, id = "plan", title = "Mine" })));
            Assert.Equal("no-surface", Reason(await other.RequestAsync("surface.close", new { callerToken = theirs, id = "plan" })));
            Assert.Equal("window-only", Reason(await other.RequestAsync("surface.action",
                new { callerToken = theirs, ownerProcessId = Caller, id = "plan", actionId = "approve" })));
            // Nor the window: the user answers a chat, and never asks as one.
            Assert.Equal("no-identity", Reason(await _window.RequestAsync("surface.update", new { @as = Caller, id = "plan", title = "Mine" })));
        }
        finally { AgentChatCallers.End(another); }
        Assert.Equal(Plan, Assert.Single(await SurfacesAsync()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task AnEndedChat_LeavesNoOpenSurface()
    {
        Result(await _agent.RequestAsync("surface.post", PlanOf(_token)));
        var waiting = WaitOn("plan");
        Assert.Equal(Plan, await HeardAsync());

        _chats.SimulateAgentExitedForTest(_session);

        Assert.Empty(Result(await _agent.AwaitReplyAsync(waiting)).GetProperty("events").EnumerateArray());
        Assert.Empty(await SurfacesAsync());
        // As of any agent that ends, the question stays for whoever takes it up (ConversationFollow.KeepAsked).
        Assert.Equal("open", (await ThePostAsync()).GetProperty("state").GetString());
        Assert.Equal("no-surface", Reason(await PressAsync("plan", "approve")));
        Assert.Equal("no-identity", Reason(await _agent.RequestAsync("surface.post", PlanOf(_token))));
    }

    private SurfaceRpcHandler Surfaces =>
        (SurfaceRpcHandler)typeof(Daemon).GetField("_surfaceHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_server)!;

    /// <summary>The chat ends after its question was looked up and before the wait is in the store.</summary>
    [Fact]
    public async Task AWaitThatBeginsAsItsChatEnds_IsOver()
    {
        Result(await _agent.RequestAsync("surface.post", PlanOf(_token)));
        var begin = Surfaces.WaitOnChat!;
        Surfaces.WaitOnChat = (caller, thread, question, callerGone) =>
        {
            _chats.SimulateAgentExitedForTest(_session);
            return begin(caller, thread, question, callerGone);
        };

        Assert.Empty(Result(await _agent.AwaitReplyAsync(WaitOn("plan"))).GetProperty("events").EnumerateArray());
        // As of any agent that ends, the question stays for whoever takes it up (ConversationFollow.KeepAsked).
        Assert.Equal("open", (await ThePostAsync()).GetProperty("state").GetString());
    }

    /// <summary>A chat resumed under its id is the same owner, also when it left a note pinned.</summary>
    [Fact]
    public async Task AChatThatRunsAgain_PostsAgain()
    {
        Result(await _agent.RequestAsync("surface.post", new { callerToken = _token, id = "note", kind = "markdown", placement = "pinned", data = new { markdown = "Kept" } }));
        _chats.SimulateAgentExitedForTest(_session);
        var again = AgentChatCallers.Begin(_session, "Antigravity chat", "antigravity", null);
        try
        {
            Result(await _agent.RequestAsync("surface.post", PlanOf(again)));
            Assert.Equal(2, (await SurfacesAsync()).Length);
        }
        finally { AgentChatCallers.End(_session); }
    }

    /// <summary>The model's <c>putLate</c>: the chat ends after its token was read and before its surface is stored.</summary>
    [Fact]
    public async Task ASurfaceThatArrivesAsItsChatEnds_IsNotLeftUp()
    {
        Surfaces.LocateTerminal = who =>
        {
            _chats.SimulateAgentExitedForTest(_session);
            return new(new PostTerminal(who, "build"));
        };

        Assert.Equal("owner-gone", Reason(await _agent.RequestAsync("surface.post", PlanOf(_token, terminal: "p-build"))));
        Assert.Empty(await SurfacesAsync());
    }

    [Fact]
    public async Task AnAnswerNobodyWaitedFor_IsInTheChatsMailbox()
    {
        Result(await _agent.RequestAsync("surface.post", PlanOf(_token)));
        Result(await _agent.AwaitReplyAsync(WaitOn("plan", 20)));
        Result(await PressAsync("plan", "approve"));

        var mail = Assert.Single(Result(await _agent.RequestAsync("msg.recv", new { callerToken = _token, willAck = true })).GetProperty("messages").EnumerateArray());
        Assert.Contains("Approve", mail.GetProperty("text").GetString());
        // Read there, it is heard: a wait does not give it a second time.
        Result(await _agent.RequestAsync("msg.ack", new { callerToken = _token, ids = new[] { mail.GetProperty("messageId").GetString() } }));
        Assert.Empty(Result(await _agent.AwaitReplyAsync(WaitOn("plan", 0))).GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task AChatHasNoTerminalToTypeACommandInto()
    {
        Assert.Equal("bad-actions", Reason(await _agent.RequestAsync("surface.post",
            PlanOf(_token, effect: new { type = "command", command = "git push" }))));
    }
}
