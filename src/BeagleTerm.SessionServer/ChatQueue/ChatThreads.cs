using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The folder a new thread works in: its own git worktree (<paramref name="Root"/>, on <paramref name="Branch"/> from
/// <paramref name="BaseSha"/> of <paramref name="Checkout"/>), and <paramref name="Cwd"/> in it, the same place in the
/// project as the chat's own folder. <paramref name="Uncommitted"/> is how many changed files of the checkout it lacks.
/// </summary>
internal sealed record ChatThreadPlace(string Cwd, string Root, string Branch, string BaseSha, string Checkout, int Uncommitted);

/// <summary>What the queue needs of the host to move a message into its own thread. Null on a surface without threads.</summary>
internal interface IChatThreadHost
{
    /// <summary>Makes a thread's folder, a new one every time. Throws <see cref="ChatQueueRefusedException"/>, composed for the user, when it cannot.</summary>
    Task<ChatThreadPlace> CreateAsync(string chatId);

    /// <summary>A folder no thread will use: removed when nothing in it would be lost.</summary>
    Task DiscardAsync(ChatThreadPlace place);

    /// <summary>Stops the thread's agent. Returns once it is gone; throws when it could not be stopped.</summary>
    Task StopAsync(string chatId);
}

/// <summary>A message that runs in its own thread, as the chat it was typed in remembers it. <see cref="Id"/> is the message's.</summary>
internal sealed record ChatThread(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("chatId")] string ChatId,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("branch")] string Branch,
    [property: JsonPropertyName("uncommitted")] int Uncommitted,
    [property: JsonPropertyName("createdAt")] long CreatedAt)
{
    public Dictionary<string, object?> ToWire() => new()
    {
        ["id"] = Id,
        ["text"] = Text,
        ["chatId"] = ChatId,
        ["cwd"] = Cwd,
        ["branch"] = Branch,
        ["uncommitted"] = Uncommitted,
        ["createdAt"] = CreatedAt,
    };

    public string ToLine() => JsonSerializer.Serialize(this);

    public static ChatThread? FromLine(string line)
    {
        try
        {
            var t = JsonSerializer.Deserialize<ChatThread>(line);
            return t is null || string.IsNullOrEmpty(t.Id) || string.IsNullOrEmpty(t.ChatId) || t.Text is null ? null : t;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>The threads a chat started, one small file per chat (kind <c>threads</c>), kept as its queue is.</summary>
internal sealed class ChatThreadStore(TranscriptStore store)
{
    public const string Kind = "threads";

    public Task SaveAsync(string chatId, IReadOnlyList<ChatThread> threads)
        => threads.Count == 0
            ? store.DeleteAsync(Kind, chatId)
            : store.ResetAsync(Kind, chatId, new TranscriptHeader { DaemonInstanceId = SessionServer.InstanceId },
                threads.Select(t => t.ToLine()).ToList());

    public Task DeleteAsync(string chatId, CancellationToken ct = default) => store.DeleteAsync(Kind, chatId, ct);

    public IEnumerable<(string ChatId, List<ChatThread> Threads)> LoadAll()
        => store.LoadAll(Kind).Where(t => !string.IsNullOrEmpty(t.Header.Key))
            .Select(t => (t.Header.Key!, t.Lines.Select(ChatThread.FromLine).OfType<ChatThread>().ToList()));
}
