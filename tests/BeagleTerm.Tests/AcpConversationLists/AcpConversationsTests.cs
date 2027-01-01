using System.Text.Json;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpConversationLists;

/// <summary>What BeagleTerm reads of an agent's <c>session/list</c>, and its search over the pages.</summary>
public class AcpConversationsTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Theory]
    [InlineData("""{"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"list":{}}}}""", true)]
    [InlineData("""{"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"resume":{}}}}""", false)]
    [InlineData("""{"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"list":null}}}""", false)]
    [InlineData("""{"agentCapabilities":{"loadSession":true}}""", false)]
    [InlineData("{}", false)]
    public void CanList_IsWhatTheAgentAnnounced(string initialized, bool expected)
        => Assert.Equal(expected, AcpConversations.CanList(Json(initialized)));

    /// <summary>An agent with these pages; records what it was asked.</summary>
    private static (Func<object, Task<JsonElement>> Ask, List<JsonElement> Asked) Agent(params string[] pages)
    {
        var asked = new List<JsonElement>();
        return (what =>
        {
            var request = JsonSerializer.SerializeToElement(what);
            asked.Add(request);
            var at = request.TryGetProperty("cursor", out var c) ? int.Parse(c.GetString()!) : 0;
            return Task.FromResult(Json(pages[at]));
        }, asked);
    }

    [Fact]
    public async Task APage_IsRead_WithoutTheChatsOwnConversation()
    {
        var (ask, asked) = Agent("""
            {"sessions":[
              {"sessionId":"now","title":"This one"},
              {"sessionId":"a","title":"Fix  the\nbuild","updatedAt":"2026-12-30T10:00:00+02:00","cwd":"/p"},
              {"sessionId":"b","title":null,"updatedAt":"not a date"},
              {"title":"no id"}, 7
            ],"nextCursor":"1"}
            """);

        var page = await AcpConversations.ReadAsync(ask, "/p", "now", null, null);

        Assert.True(page.Supported);
        Assert.Equal("1", page.NextCursor);
        Assert.Equal(new AcpConversation("a", "Fix the build", new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), "/p"), page.Items[0]);
        Assert.Equal(new AcpConversation("b", "Untitled conversation", null, null), page.Items[1]);
        Assert.Equal(2, page.Items.Count);
        // Cursor refuses a cursor it did not give.
        Assert.False(asked.Single().TryGetProperty("cursor", out _));
    }

    [Fact]
    public async Task ASearch_ReadsOnUntilSomethingMatches()
    {
        var (ask, asked) = Agent(
            """{"sessions":[{"sessionId":"a","title":"Docs"}],"nextCursor":"1"}""",
            """{"sessions":[{"sessionId":"b","title":"Login page tests"}],"nextCursor":"2"}""",
            """{"sessions":[{"sessionId":"c","title":"Login"}]}""");

        var page = await AcpConversations.ReadAsync(ask, "/p", null, "tests LOGIN", null);

        Assert.Equal(["b"], page.Items.Select(c => c.Id));
        Assert.Equal("2", page.NextCursor);
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public async Task AnAgentThatRepeatsItsCursor_IsNotAskedForever()
    {
        var asked = 0;
        var page = await AcpConversations.ReadAsync(
            _ => { asked++; return Task.FromResult(Json("""{"sessions":[],"nextCursor":"same"}""")); }, "/p", null, "x", null);

        Assert.Null(page.NextCursor);
        Assert.Equal(2, asked);
    }

    [Theory]
    [InlineData("""{"sessions":"none"}""")]
    [InlineData("[]")]
    public async Task AnAnswerOfAnotherShape_IsAnEmptyPage(string answer)
        => Assert.Empty((await AcpConversations.ReadAsync(_ => Task.FromResult(Json(answer)), "/p", null, null, null)).Items);

    [Fact]
    public async Task ALongTitle_IsCut_AndNeverInsideACharacter()
    {
        var title = new string('a', 199) + "😀 and more";
        var (ask, _) = Agent(JsonSerializer.Serialize(new { sessions = new[] { new { sessionId = "a", title } } }));

        var page = await AcpConversations.ReadAsync(ask, "/p", null, null, null);

        Assert.Equal(new string('a', 199) + "…", page.Items.Single().Title);
    }
}
