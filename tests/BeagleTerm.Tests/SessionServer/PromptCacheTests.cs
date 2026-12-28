using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.PromptCache;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.PromptCacheWarning;

/// <summary>What answering a paused agent costs (docs/features/prompt-cache-warning.md): the rule, what Claude Code's file says, and the board.</summary>
public sealed class PromptCacheTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
    private const string Conversation = "5d0c2b6e-52f1-4c0b-8a53-0a4b1b6c9d11";
    private readonly string _projects = Directory.CreateTempSubdirectory("bt-prompt-cache-").FullName;

    public void Dispose() => Directory.Delete(_projects, recursive: true);

    private static PromptCacheStatus After(double minutes, long? tokens = 180_000, double? lifetimeMinutes = 60, TimeSpan? longest = null) =>
        PromptCacheStatus.Of(new(T0, tokens, lifetimeMinutes is { } m ? TimeSpan.FromMinutes(m) : null, longest ?? PromptCacheStatus.ClaudeLongest),
            100_000, T0.AddMinutes(minutes));

    [Theory]
    [InlineData(0, 60, PromptCacheStatus.Warm, false)]
    [InlineData(49, 60, PromptCacheStatus.Warm, false)]
    [InlineData(50, 60, PromptCacheStatus.Lapsing, true)]
    [InlineData(60, 60, PromptCacheStatus.Lapsed, true)]
    [InlineData(3, 5, PromptCacheStatus.Warm, false)]
    [InlineData(4, 5, PromptCacheStatus.Lapsing, true)]
    [InlineData(5, 5, PromptCacheStatus.Lapsed, true)]
    public void AKnownLifetime_DecidesTheState(double minutes, double lifetime, string state, bool warns)
    {
        var status = After(minutes, lifetimeMinutes: lifetime);
        Assert.Equal((state, warns), (status.State, status.Warns));
        Assert.Equal(T0.AddMinutes(lifetime), status.WarmUntil);
    }

    [Theory]
    [InlineData(99_999L, false)]
    [InlineData(100_000L, true)]
    public void OnlyALargeContext_IsWarnedOf(long tokens, bool warns)
    {
        Assert.Equal(warns, After(55, tokens).Warns);
        Assert.Equal(warns, After(180, tokens).Warns);
    }

    [Fact]
    public void AnUnknownSize_IsWarnedOfOnlyOnceTheCacheLapsed()
    {
        Assert.False(After(55, tokens: null).Warns);
        var lapsed = After(180, tokens: null);
        Assert.True(lapsed.Warns);
        Assert.Null(lapsed.ContextTokens);
    }

    [Fact]
    public void AnUnknownLifetime_IsUnknownUntilTheLongestOneIsOver()
    {
        var day = PromptCacheStatus.OtherLongest;
        var before = After(23 * 60, lifetimeMinutes: null, longest: day);
        Assert.Equal((PromptCacheStatus.Unknown, false, (DateTime?)null), (before.State, before.Warns, before.WarmUntil));
        Assert.Equal((PromptCacheStatus.Lapsed, true), (After(24 * 60, lifetimeMinutes: null, longest: day).State, After(24 * 60, lifetimeMinutes: null, longest: day).Warns));
    }

    // ---- Claude Code's file -------------------------------------------------------------------------

    private static string Reply(int minutes, int read, int hour = 0, int five = 0, string extra = "") =>
        $$$"""{"type":"assistant",{{{extra}}}"timestamp":"{{{T0.AddMinutes(minutes):O}}}","message":{"role":"assistant","usage":{"input_tokens":10,"cache_read_input_tokens":{{{read}}},"cache_creation_input_tokens":{{{hour + five}}},"cache_creation":{"ephemeral_1h_input_tokens":{{{hour}}},"ephemeral_5m_input_tokens":{{{five}}} } } } }""";
    private const string User = """{"type":"user","timestamp":"2026-12-28T12:00:00Z","message":{"role":"user","content":"the \"usage\" of it"}}""";
    private const string Compacted = """{"type":"system","subtype":"compact_boundary","timestamp":"2026-12-28T12:00:00Z"}""";

    private static PromptCacheFacts? Tail(params string[] lines) => ClaudeUsageTail.Of(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"), fromStart: true);

    [Fact]
    public void TheLastReply_GivesTheTimeAndTheWholeContext()
    {
        var facts = Tail(Reply(0, 5_000, hour: 100), Reply(7, 170_000, hour: 2_000), User);
        Assert.Equal(new PromptCacheFacts(T0.AddMinutes(7), 172_010, TimeSpan.FromHours(1), PromptCacheStatus.ClaudeLongest), facts);
    }

    [Fact]
    public void AReplyThatWroteNothing_TakesTheLifetimeOfTheOneBefore() =>
        Assert.Equal((TimeSpan.FromMinutes(5), 9_010L), (Tail(Reply(0, 5_000, five: 100), Reply(7, 9_000))!.Lifetime, Tail(Reply(0, 5_000, five: 100), Reply(7, 9_000))!.ContextTokens));

    [Fact]
    public void ASubagentsReplyAndAnApiError_AreNotTheAgents()
    {
        var facts = Tail(Reply(1, 170_000, hour: 10), Reply(8, 3_000, five: 10, extra: "\"isSidechain\":true,"), Reply(9, 1, extra: "\"isApiErrorMessage\":true,"));
        Assert.Equal((T0.AddMinutes(1), TimeSpan.FromHours(1)), (facts!.RepliedAt, facts.Lifetime));
    }

    [Fact]
    public void CompactedSinceTheLastReply_NothingIsKnown()
    {
        Assert.Null(Tail(Reply(1, 170_000, hour: 10), Compacted));
        Assert.Equal(20_020, Tail(Reply(1, 170_000, hour: 10), Compacted, Reply(2, 20_000, hour: 10))!.ContextTokens);
    }

    [Fact]
    public void NoReplyOrABrokenLine_IsNothingKnown()
    {
        Assert.Null(Tail(User));
        Assert.Null(Tail("""{"type":"assistant","message":{"usage":"""));
        Assert.Null(ClaudeUsageTail.Of(Encoding.UTF8.GetBytes(Reply(1, 5, hour: 5)[20..] + "\n"), fromStart: false));
    }

    // ---- the board ----------------------------------------------------------------------------------

    [Fact]
    public void TheBoard_FollowsAConversationAndForgetsAnAgentThatIsGone()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(T0.AddHours(3)));
        var agents = new List<PromptCacheBoard.Agent>
        {
            new("claude", false, Conversation: (Conversation, 0)),
            new("acp-1", true, new PromptCacheFacts(T0.AddDays(-2), null, null, PromptCacheStatus.OtherLongest)),
            new("silent", false),
        };
        var threshold = 100_000L;
        var board = new PromptCacheBoard(() => agents, _ => _projects, () => threshold, time);
        board.Look();
        Assert.Equal(["acp-1"], board.Warnings().Select(w => w.AgentId));

        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(_projects, "-home-dev-app")).FullName, Conversation + ".jsonl");
        File.WriteAllText(file, Reply(0, 180_000, hour: 10) + "\n");
        time.Advance(TimeSpan.FromSeconds(31));
        board.Look();
        Assert.Equal(["acp-1", "claude"], board.Warnings().Select(w => w.AgentId));
        var wire = JsonSerializer.SerializeToElement(board.Of("claude")!.Wire());
        Assert.Equal((180_020L, "lapsed", new DateTimeOffset(T0).ToUnixTimeMilliseconds(), false),
            (wire.GetProperty("contextTokens").GetInt64(), wire.GetProperty("state").GetString(), wire.GetProperty("repliedAt").GetInt64(), wire.GetProperty("working").GetBoolean()));

        threshold = 200_000;
        Assert.Equal(["acp-1"], board.Warnings().Select(w => w.AgentId));
        threshold = 100_000;

        File.AppendAllText(file, Reply(180, 181_000, hour: 10) + "\n");
        board.Look();
        Assert.Equal(PromptCacheStatus.Warm, board.Of("claude")!.Status.State);

        agents.RemoveAt(0);
        board.Look();
        Assert.Null(board.Of("claude"));
        Assert.Null(board.Of("silent"));
    }
}
