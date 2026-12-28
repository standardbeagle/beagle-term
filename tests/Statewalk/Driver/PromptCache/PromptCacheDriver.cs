using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.PromptCache;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/prompt-cache.kdl against the daemon's <see cref="PromptCacheBoard"/> and <see cref="PromptCacheRpcHandler"/>, which read one
/// conversation file of the scenario's own folder by a test clock.
///
/// Bindings (environment; what Claude Code writes, as lines of the file):
///   replyLarge / replySmall   an <c>assistant</c> line dated now, with that usage and a one-hour cache
///   compacted                 a <c>compact_boundary</c> line
///   other                     a line that is no reply, dated now
///   nearLarge / nearOther     the clock moves on 55 minutes; past: ten more
/// The board looks after each. Observed: <c>process.promptCaches</c> from the window (Line); the clock against the last reply
/// (Rest) and what was written last (Size) are the scenario's own.
/// </summary>
sealed class PromptCacheDriver : IScenarioDriver
{
    public const string Fixture = "claude-cached";
    private const string Conversation = "0b6f3c1e-7a52-4d0e-9a35-5f1f2f6a7c10";
    private const string AgentId = "sw-prompt-cache";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
    private readonly string _file;
    private readonly PromptCacheRpcHandler _handler;
    private readonly Peer _window;
    private DateTime _repliedAt;
    private string _size = "";

    public PromptCacheDriver(string directory)
    {
        var projects = Path.Combine(directory, "projects");
        _file = Path.Combine(Directory.CreateDirectory(Path.Combine(projects, ClaudeSessionDirectory.Encode("/home/dev/app"))).FullName, Conversation + ".jsonl");
        WriteReply("Large", 180_000);
        var clients = new ConcurrentDictionary<string, ServerClient>();
        _window = new Peer(clients);
        _window.Client.TryDeclareWindow();
        var board = new PromptCacheBoard(() => [new(AgentId, Working: false, Conversation: (Conversation, 0))], _ => projects, () => 100_000, _time);
        _handler = new PromptCacheRpcHandler(board, () => clients.Values);
        _handler.Look();
    }

    public void Dispose() => _handler.Dispose();

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void Write(object line)
    {
        File.AppendAllText(_file, JsonSerializer.Serialize(line) + "\n");
        File.SetLastWriteTimeUtc(_file, Now);
    }

    private void WriteReply(string size, int tokens)
    {
        (_repliedAt, _size) = (Now, size);
        Write(new
        {
            type = "assistant", isSidechain = false, timestamp = Now.ToString("O"),
            message = new { role = "assistant", usage = new { input_tokens = 10, cache_read_input_tokens = tokens - 1010, cache_creation_input_tokens = 1000,
                cache_creation = new { ephemeral_1h_input_tokens = 1000, ephemeral_5m_input_tokens = 0 } } },
        });
    }

    public Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        switch (r.Action)
        {
            case "replyLarge": WriteReply("Large", 180_000); break;
            case "replySmall": WriteReply("Small", 20_000); break;
            case "nearLarge" or "nearOther": _time.Advance(_repliedAt + TimeSpan.FromMinutes(55) - Now); break;
            case "past": _time.Advance(_repliedAt + TimeSpan.FromMinutes(65) - Now); break;
            case "compacted":
                _size = "Unknown";
                Write(new { type = "system", subtype = "compact_boundary", timestamp = Now.ToString("O") });
                break;
            case "other": Write(new { type = "system", subtype = "informational", timestamp = Now.ToString("O"), content = "a reminder" }); break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        _handler.Look();
        return Task.FromResult(Reply.Done());
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Size": return Reply.Ok(_size);
            case "Rest":
                var rested = Now - _repliedAt;
                return Reply.Ok(rested >= TimeSpan.FromHours(1) ? "Past" : rested >= TimeSpan.FromMinutes(50) ? "Near" : "Fresh");
        }
        var frame = await Rpc.CallAsync(_handler, _window, PromptCacheRpcHandler.ListMethod, new JsonObject());
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"process.promptCaches refused: {refused.Code}");
        return Reply.Ok(frame.GetProperty("result").GetProperty("agents").GetArrayLength() > 0 ? "Shown" : "None");
    }
}
