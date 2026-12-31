using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Agents;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The folder a new thread works in: its own git worktree (<paramref name="Root"/>, on <paramref name="Branch"/> from
/// <paramref name="BaseSha"/> of <paramref name="Checkout"/>), and <paramref name="Cwd"/> in it, the same place in the
/// project as the chat's own folder. <paramref name="Uncommitted"/> is how many changed files of the chat's checkout it lacks.
/// </summary>
internal sealed record ChatThreadPlace(string Cwd, string Root, string Branch, string BaseSha, string Checkout, int Uncommitted);

/// <summary>What the queue needs of the host to move a message into its own thread. Null on a surface without threads.</summary>
internal interface IChatThreadHost
{
    /// <summary>Makes a thread's folder, a new one every time. Throws <see cref="ChatQueueRefusedException"/>, composed for the user, when it cannot.</summary>
    Task<ChatThreadPlace> CreateAsync(string chatId);

    /// <summary>Whether a thread of this chat could get a folder of its own. Cheap; false when that is not known.</summary>
    Task<bool> CanCreateAsync(string chatId);

    /// <summary>A folder no thread will use: removed when nothing in it would be lost.</summary>
    Task DiscardAsync(ChatThreadPlace place);

    /// <summary>Stops the thread's agent. Returns once it is gone; throws when it could not be stopped.</summary>
    Task StopAsync(string chatId);

    /// <summary>What was changed in a thread's folder since <paramref name="baseSha"/>; null when that cannot be read.</summary>
    Task<ChatThreadChanges?> ChangesAsync(string root, string baseSha);
}

/// <summary>
/// How a thread's last turn ended: its <paramref name="Outcome"/> (<see cref="AgentTurnOutcomes"/>, null when unknown), the
/// agent's last <paramref name="Message"/>, and what is changed in its folder (<paramref name="Files"/> null: unknown).
/// </summary>
internal sealed record ChatThreadResult(
    [property: JsonPropertyName("outcome")] string? Outcome,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("files")] int? Files,
    [property: JsonPropertyName("names")] IReadOnlyList<string> Names);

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
    /// <summary>Its worktree and the commit that began at. Null in a list an older daemon wrote.</summary>
    [JsonPropertyName("root")] public string? Root { get; init; }
    [JsonPropertyName("baseSha")] public string? BaseSha { get; init; }

    [JsonPropertyName("result")] public ChatThreadResult? Result { get; init; }

    /// <summary>The turn <see cref="Result"/> is of, as the thread's own process counts them.</summary>
    [JsonPropertyName("turn")] public long Turn { get; init; }

    /// <summary>The result goes with the user's next message in the chat; <see cref="Told"/>: it went.</summary>
    [JsonPropertyName("telling")] public bool Telling { get; init; }
    [JsonPropertyName("told")] public bool Told { get; init; }

    /// <summary>Taken off the list by the user, and kept only until its result is told.</summary>
    [JsonPropertyName("hidden")] public bool Hidden { get; init; }

    /// <summary>A turn runs in it, so <see cref="Result"/> is not its last word. Not kept: a restart ends the turn.</summary>
    [JsonIgnore] public bool Working { get; init; }

    private const int NoteTitleChars = 80;
    private const int NoteMessageChars = 600;

    /// <summary>The two lines Claude is told in the chat that started the thread.</summary>
    public string Note()
    {
        var how = Result?.Outcome switch
        {
            AgentTurnOutcomes.Failed => "ended with an error",
            AgentTurnOutcomes.Cancelled => "was stopped",
            AgentTurnOutcomes.Exited => "ended early",
            _ => "finished",
        };
        var files = Result?.Files switch
        {
            null => "",
            0 => " No files changed.",
            1 => $" 1 file changed on branch {Branch}, not merged.",
            { } n => $" {n} files changed on branch {Branch}, not merged.",
        };
        var said = OneLine(Result?.Message, NoteMessageChars);
        return $"[A separate thread {how}: {OneLine(Text, NoteTitleChars)}.{files} Its folder: {Cwd}]"
            + (said.Length == 0 ? "" : $"\n[Its last message: {said}]");
    }

    private static string OneLine(string? text, int max)
    {
        var line = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : Cut(line, max) + "…";
    }

    /// <summary>At most <paramref name="max"/> characters, never half of a pair.</summary>
    internal static string Cut(string text, int max)
        => text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    public Dictionary<string, object?> ToWire() => new()
    {
        ["id"] = Id,
        ["text"] = Text,
        ["chatId"] = ChatId,
        ["cwd"] = Cwd,
        ["branch"] = Branch,
        ["uncommitted"] = Uncommitted,
        ["createdAt"] = CreatedAt,
        ["result"] = Working || Result is null ? null : new Dictionary<string, object?>
        {
            ["outcome"] = Result.Outcome,
            ["message"] = Result.Message,
            ["files"] = Result.Files,
            ["names"] = Result.Names,
            // Without its folder's start there is no change to show.
            ["review"] = !string.IsNullOrEmpty(Root) && !string.IsNullOrEmpty(BaseSha) && Result.Files is > 0,
        },
        ["telling"] = Telling,
        ["told"] = Told,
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

/// <summary>The file of a chat's threads as it was read. <paramref name="Former"/>: the ids whose files it was written to replace.</summary>
internal sealed record ChatThreadList(string ChatId, List<ChatThread> Threads, DateTime Written, IReadOnlyList<string> Former)
{
    /// <summary>Which of two files of one chat is its own: the one that names the other, else the one written last.</summary>
    public bool Replaces(ChatThreadList other)
    {
        var names = Former.Contains(other.ChatId);
        return names != other.Former.Contains(ChatId) ? names : Written > other.Written;
    }
}

/// <summary>The threads a chat started, one small file per chat (kind <c>threads</c>), kept as its queue is.</summary>
internal sealed class ChatThreadStore(TranscriptStore store)
{
    public const string Kind = "threads";

    private readonly SmallFilesRead _files = new(store, Kind);

    /// <inheritdoc cref="SmallFilesRead.IsUnread"/>
    public bool IsUnread(string chatId) => _files.IsUnread(chatId);

    /// <inheritdoc cref="SmallFilesRead.Unread"/>
    public List<string> Unread() => _files.Unread();

    /// <inheritdoc cref="SmallFilesRead.MarkRead"/>
    public void MarkRead(string chatId) => _files.MarkRead(chatId);

    /// <summary>Reads one of <see cref="Unread"/>, which stays unread until <see cref="MarkRead"/>. Null, and settled, when it holds no list.</summary>
    public async Task<ChatThreadList?> ReadLateAsync(string path)
    {
        if (await store.LoadFileAsync(path).ConfigureAwait(false) is { Header.Key: { Length: > 0 } chatId } t && store.PathFor(Kind, chatId) == path)
            return ListOf(t);
        _files.Settle(path);
        return null;
    }

    /// <param name="formerIds">Ids whose files this one replaces and which are deleted next: a crash in between leaves both.</param>
    public Task SaveAsync(string chatId, IReadOnlyList<ChatThread> threads, IReadOnlyList<string>? formerIds = null)
    {
        if (threads.Count == 0) return DeleteAsync(chatId);
        MarkRead(chatId);
        var header = new TranscriptHeader { DaemonInstanceId = SessionServer.InstanceId, FormerKeys = formerIds is { Count: > 0 } ? formerIds : null };
        return store.ResetAsync(Kind, chatId, header,
                threads.Select(t => t.ToLine()).ToList(), callerTriesAgain: true);
    }

    public Task DeleteAsync(string chatId, CancellationToken ct = default) => store.DeleteAsync(Kind, chatId, ct, callerTriesAgain: true);

    /// <summary>Every list that can be read, the one written first in front.</summary>
    public IReadOnlyList<ChatThreadList> LoadAll()
    {
        List<ChatThreadList> lists = [.. store.LoadAll(Kind).Where(t => !string.IsNullOrEmpty(t.Header.Key)).Select(ListOf)];
        foreach (var list in lists) MarkRead(list.ChatId);
        _files.Loaded();
        return lists;
    }

    private static ChatThreadList ListOf(RecoveredTranscript t) =>
        new(t.Header.Key!, [.. t.Lines.Select(ChatThread.FromLine).OfType<ChatThread>()], t.Header.Created, t.Header.FormerKeys ?? []);
}
