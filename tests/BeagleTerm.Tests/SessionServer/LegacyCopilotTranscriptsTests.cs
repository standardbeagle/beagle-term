using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

// Not BeagleTerm.Tests.Copilot / .Acp: the fast gate excludes those namespaces, and this is pure logic over a temp dir.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// BeagleTerm no longer runs the Copilot SDK, but the chats it ran left transcripts on each host and desktops that
/// still record them. <c>copilot.transcript</c> is the one read that brings such a chat back, read-only; it never
/// deletes the file (a transcript is core data).
/// </summary>
public sealed class LegacyCopilotTranscriptsTests : IAsyncLifetime
{
    /// <summary>
    /// What a Copilot SDK chat's journal held: one serialized <c>copilot.*</c> notification per line, as
    /// <c>AgentSessionJournal</c> recorded them — two turns, a tool call, reasoning and usage the reader drops, an
    /// error, a damaged line, and the exit.
    /// </summary>
    private static readonly string[] Fixture =
    [
        """{"jsonrpc":"2.0","method":"copilot.turnBegan","params":{"sessionId":"cp-1"}}""",
        """{"jsonrpc":"2.0","method":"copilot.reasoning","params":{"sessionId":"cp-1","content":"thinking..."}}""",
        """{"jsonrpc":"2.0","method":"copilot.delta","params":{"sessionId":"cp-1","content":"Hello, "}}""",
        """{"jsonrpc":"2.0","method":"copilot.delta","params":{"sessionId":"cp-1","content":"world."}}""",
        """{"jsonrpc":"2.0","method":"copilot.toolStart","params":{"sessionId":"cp-1","toolName":"read_file"}}""",
        """{"jsonrpc":"2.0","method":"copilot.toolComplete","params":{"sessionId":"cp-1","toolName":"read_file"}}""",
        """{"jsonrpc":"2.0","method":"copilot.delta","params":{"sessionId":"cp-1","content":"The file says hi."}}""",
        """{"jsonrpc":"2.0","method":"copilot.usage","params":{"sessionId":"cp-1","inputTokens":12}}""",
        """{"jsonrpc":"2.0","method":"copilot.idle","params":{"sessionId":"cp-1"}}""",
        """{"jsonrpc":"2.0","method":"copilot.delta","par""",
        """{"jsonrpc":"2.0","method":"copilot.turnBegan","params":{"sessionId":"cp-1"}}""",
        """{"jsonrpc":"2.0","method":"copilot.error","params":{"sessionId":"cp-1","error":"rate limited"}}""",
        """{"jsonrpc":"2.0","method":"copilot.exited","params":{"sessionId":"cp-1"}}""",
    ];

    private static readonly (string Role, string Content)[] Expected =
    [
        ("assistant", "Hello, world."),
        ("tool", "Ran read_file"),
        ("assistant", "The file says hi."),
        ("system", "Error: rate limited"),
        ("system", "The Copilot session ended."),
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "legacy-copilot-" + Guid.NewGuid().ToString("N"));
    private TranscriptStore _store = null!;

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Fold_ShowsTheAnswersToolsErrorsAndExit_AndSkipsWhatOnlyMeantSomethingLive()
    {
        var messages = LegacyCopilotTranscripts.Fold(Fixture);
        Assert.Equal(Expected, messages.Select(m => (m.Role, m.Content)));
    }

    [Fact]
    public async Task Transcript_OfARecordedChat_IsFoundAndFolded_AndTheFileIsKept()
    {
        _store.Begin("copilot", "cp-1", new TranscriptHeader { Command = "copilot", DaemonInstanceId = "d-old" });
        foreach (var line in Fixture) _store.Append("copilot", "cp-1", line);
        await _store.FlushAsync();
        var path = _store.PathFor("copilot", "cp-1");

        var result = await DispatchAsync(new LegacyCopilotTranscripts(_store), """{"sessionId":"cp-1"}""");

        Assert.Equal("cp-1", result.GetProperty("sessionId").GetString());
        Assert.True(result.GetProperty("found").GetBoolean());
        Assert.Equal(Expected, result.GetProperty("messages").EnumerateArray()
            .Select(m => (m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!)));
        Assert.True(result.TryGetProperty("lastActivityUtc", out _));
        Assert.True(File.Exists(path)); // read, never deleted
    }

    [Fact]
    public async Task Transcript_OfAChatWithNoFile_IsNotFound()
    {
        var result = await DispatchAsync(new LegacyCopilotTranscripts(_store), """{"sessionId":"never"}""");

        Assert.False(result.GetProperty("found").GetBoolean());
        Assert.Empty(result.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task Transcript_OnADaemonWithTranscriptsOff_IsNotFound()
    {
        var result = await DispatchAsync(new LegacyCopilotTranscripts(null), """{"sessionId":"cp-1"}""");
        Assert.False(result.GetProperty("found").GetBoolean());
    }

    private static async Task<JsonElement> DispatchAsync(IRpcHandler handler, string rawParams)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        var request = JsonRpcProtocol.TryParseRequest(
            $$"""{"jsonrpc":"2.0","id":1,"method":"copilot.transcript","params":{{rawParams}}}""")!;

        await handler.HandleAsync("copilot.transcript", client, request, CancellationToken.None);

        foreach (var line in Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out _))
                return doc.RootElement.GetProperty("result").Clone();
        }
        Assert.Fail("no response");
        return default;
    }
}
