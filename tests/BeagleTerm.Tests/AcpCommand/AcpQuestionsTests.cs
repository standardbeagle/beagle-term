using System.Text.Json;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// An agent's question mid-turn (ACP <c>elicitation/create</c>): what the chat is sent, and what the
/// agent gets back. The form is trimmed from what codex-acp sent for a plan-mode question on
/// 2026-12-12.
/// </summary>
public class AcpQuestionsTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void FormQuestion_IsSentToTheChatAsAPendingPromptOfKindElicitation()
    {
        var (payload, immediate) = AcpQuestions.Prepare("req-1", Json("""
        {"sessionId":"s","toolCallId":"call_1","mode":"form","message":"Codex needs your input to continue.",
         "requestedSchema":{"type":"object","properties":{"color":{"type":"string","title":"Which color?",
           "oneOf":[{"const":"Red","title":"Red"},{"const":"Blue","title":"Blue"}]}},"required":["color"]}}
        """));

        Assert.Null(immediate);
        var chat = Json(payload!);
        Assert.Equal("req-1", chat.GetProperty("requestId").GetString());
        Assert.Equal("elicitation", chat.GetProperty("kind").GetString());
        Assert.Equal(0, chat.GetProperty("options").GetArrayLength());
        Assert.Equal("Codex needs your input to continue.", chat.GetProperty("toolCall").GetProperty("title").GetString());
        var e = chat.GetProperty("elicitation");
        Assert.Equal("form", e.GetProperty("mode").GetString());
        Assert.Equal("Blue", e.GetProperty("requestedSchema").GetProperty("properties").GetProperty("color")
            .GetProperty("oneOf")[1].GetProperty("const").GetString());
    }

    [Fact]
    public void AnAnswerThatIsKept_LeavesOutWhatWasGivenInASecretField()
    {
        var (payload, _) = AcpQuestions.Prepare("r", Json("""
        {"mode":"form","requestedSchema":{"type":"object","properties":{
          "key":{"type":"string","_meta":{"codex":{"isSecret":true}}}, "pin":{"type":"integer","format":"password"}, "name":{"type":"string"}}}}
        """));
        var kept = AcpQuestions.WithoutSecrets(payload!, Json("""{"key":"k-1","key_other":"k-2","pin":4711,"name":"Ada"}"""))!.Value.GetRawText();
        Assert.DoesNotContain("k-1", kept);
        Assert.DoesNotContain("k-2", kept);
        Assert.DoesNotContain("4711", kept);
        Assert.Contains("Ada", kept);
    }

    [Fact]
    public void UrlQuestion_CarriesTheUrlAndItsHost()
    {
        var (payload, _) = AcpQuestions.Prepare("req-2", Json("""
        {"sessionId":"s","mode":"url","message":"Sign in to continue","url":"https://example.com/device?code=1","elicitationId":"e1"}
        """));

        var e = Json(payload!).GetProperty("elicitation");
        Assert.Equal("url", e.GetProperty("mode").GetString());
        Assert.Equal("https://example.com/device?code=1", e.GetProperty("url").GetString());
        Assert.Equal("example.com", e.GetProperty("site").GetString());
    }

    [Theory]
    [InlineData("""{"mode":"url","url":"file:///etc/passwd"}""")]
    [InlineData("""{"mode":"url","url":"vscode://open"}""")]
    [InlineData("""{"mode":"url"}""")]
    [InlineData("""{"mode":"form"}""")]
    [InlineData("""{"mode":"telepathy","requestedSchema":{}}""")]
    [InlineData("""[]""")]
    public void QuestionTheChatCannotShow_IsDeclinedAtOnce(string request)
    {
        var (payload, immediate) = AcpQuestions.Prepare("r", Json(request));

        Assert.Null(payload);
        Assert.Equal("""{"action":"decline"}""", JsonSerializer.Serialize(immediate));
    }

    [Fact]
    public void Reply_CarriesTheFormContentOnAccept()
    {
        var reply = AcpQuestions.Reply(new AcpQuestionAnswer("accept", Json("""{"color":"Blue"}""")), cancelled: false);
        Assert.Equal("""{"action":"accept","content":{"color":"Blue"}}""", JsonSerializer.Serialize(reply));
    }

    [Theory]
    [InlineData("decline", false, """{"action":"decline"}""")]
    [InlineData("accept", true, """{"action":"cancel"}""")]
    [InlineData("shrug", false, """{"action":"cancel"}""")]
    public void Reply_NeverPassesOnWhatTheProtocolDoesNotHave(string action, bool cancelled, string expected)
    {
        var reply = AcpQuestions.Reply(new AcpQuestionAnswer(action, Json("""{"x":1}""")), cancelled);
        Assert.Equal(expected, JsonSerializer.Serialize(reply));
    }

    [Fact]
    public void Answer_IsReadFromThePermissionResponse()
    {
        Assert.Null(AcpQuestionAnswer.From(null));
        Assert.Null(AcpQuestionAnswer.From(Json("""{"content":{}}""")));
        var answer = AcpQuestionAnswer.From(Json("""{"action":"accept","content":{"q1":"2"}}"""))!;
        Assert.Equal("accept", answer.Action);
        Assert.Equal("2", answer.Content!.Value.GetProperty("q1").GetString());
    }
}
