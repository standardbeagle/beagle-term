using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Outcome = BeagleTerm.SessionServer.AutoContinue.Outcome;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// Auto-continue for the chats (AC2): the journal works out on read-back whether a recovered chat's turn was cut
/// (<see cref="AgentSessionEntry.CutMidTurnOf"/>), a <c>/claude</c> pipe's transcript says the same
/// (<see cref="PipesTurnTail"/>), and every one-shot continue claims its (conversation, cut) under the coordinator's
/// guardrails (<see cref="AutoContinue.TryClaim"/>).
/// </summary>
public class AutoContinueChatTests
{
    private static string N(string method) => JsonRpcProtocol.SerializeNotification(method, new { sessionId = "s" });

    [Fact]
    public void AChatWhoseLastMarkerIsATurnBegan_WasCutMidTurn() =>
        Assert.True(AgentSessionEntry.CutMidTurnOf([N("acp.created"), N("acp.turnBegan"), N("acp.delta"), N("acp.toolStart")]));

    [Fact]
    public void AChatWhoseLastMarkerIsAnIdle_WasNot()
    {
        Assert.False(AgentSessionEntry.CutMidTurnOf([N("copilot.turnBegan"), N("copilot.delta"), N("copilot.idle"), N("copilot.usage")]));
        Assert.False(AgentSessionEntry.CutMidTurnOf([N("acp.turnBegan"), N("acp.exited")]));
    }

    [Fact]
    public void AChatWithNoTurnMarkers_SaysNothing() =>
        Assert.False(AgentSessionEntry.CutMidTurnOf([N("acp.delta"), "not json", "{}"]));

    private static RecoveredTranscript Transcript(string daemon, params string[] lines) =>
        new(new TranscriptHeader { Kind = "acp", Key = "s", DaemonInstanceId = daemon }, lines, DateTime.UtcNow);

    [Fact]
    public void OnlyAPreviousDaemonsTranscript_CanBeCut()
    {
        Assert.True(AgentSessionEntry.FromTranscript("s", Transcript("previous-daemon", N("acp.turnBegan"))).Summarize().CutMidTurn);
        // This daemon's own transcript (its chat was swept, not cut): never.
        Assert.False(AgentSessionEntry.FromTranscript("s", Transcript(BeagleTerm.SessionServer.SessionServer.InstanceId, N("acp.turnBegan"))).Summarize().CutMidTurn);
        Assert.False(AgentSessionEntry.FromTranscript("s", Transcript("previous-daemon", N("acp.turnBegan"), N("acp.idle"))).Summarize().CutMidTurn);
    }

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void APipeWithTurnOutputAfterItsLastResult_WasCut()
    {
        Assert.True(PipesTurnTail.CutMidTurn([
            B64("{\"type\":\"system\",\"subtype\":\"init\"}\n{\"type\":\"result\",\"subtype\":\"success\"}\n"),
            B64("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"tool_use\"}]}}\n{\"type\":\"us"),
            B64("er\",\"message\":{\"content\":[{\"type\":\"tool_result\"}]}}\n"),
        ]));
    }

    [Fact]
    public void APipeEndingOnAResult_WasNot()
    {
        Assert.False(PipesTurnTail.CutMidTurn([
            B64("{\"type\":\"assistant\",\"message\":{}}\n"),
            B64("{\"type\":\"result\",\"subtype\":\"success\"}\n{\"type\":\"system\",\"subtype\":\"status\"}\n"),
        ]));
        Assert.False(PipesTurnTail.CutMidTurn([]));
        Assert.False(PipesTurnTail.CutMidTurn(["!!not base64!!"]));
    }

    [Fact]
    public void TryClaim_IsOncePerCut_OnlyForAnOpenTurn_AndRespectsTurnOffAndTheCap()
    {
        var time = new FakeTimeProvider();
        var c = new AutoContinue(time) { Enabled = true };
        Assert.Equal(Outcome.TurnNotOpen, c.TryClaim("acp:a", "cut-1", turnOpen: false));
        Assert.Null(c.TryClaim("acp:a", "cut-1", turnOpen: true));
        Assert.Equal(Outcome.AlreadyDone, c.TryClaim("acp:a", "cut-1", turnOpen: true));
        Assert.Null(c.TryClaim("acp:a", "cut-2", turnOpen: true));

        c.TurnOffConversation("acp:b");
        Assert.Equal(Outcome.TurnedOff, c.TryClaim("acp:b", "cut-1", turnOpen: true));

        for (var i = 2; i < AutoContinue.CapCount; i++) Assert.Null(c.TryClaim("k" + i, "cut", turnOpen: true));
        Assert.Equal(Outcome.RateLimited, c.TryClaim("over", "cut", turnOpen: true));
        time.Advance(AutoContinue.CapWindow);
        Assert.Null(c.TryClaim("over", "cut", turnOpen: true));

        c.Enabled = false;
        Assert.Equal(Outcome.Off, c.TryClaim("x", "cut", turnOpen: true));
    }

    [Fact]
    public void TheClaudePipePrompt_IsOneStreamJsonUserMessage()
    {
        var line = Encoding.UTF8.GetString(Convert.FromBase64String(ProcessRpcHandler.StreamJsonPrompt("continue")));
        Assert.EndsWith("\n", line);
        Assert.Single(line.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var root = JsonDocument.Parse(line).RootElement;
        Assert.Equal("user", root.GetProperty("type").GetString());
        var content = root.GetProperty("message").GetProperty("content")[0];
        Assert.Equal("text", content.GetProperty("type").GetString());
        Assert.Equal("continue", content.GetProperty("text").GetString());
    }
}
