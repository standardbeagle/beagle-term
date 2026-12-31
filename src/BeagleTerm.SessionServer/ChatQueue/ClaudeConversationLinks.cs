using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Agents;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What BeagleTerm knows of a Claude conversation that its own file does not say: the one it came from, the folder it goes on in,
/// and the name the user gave it.
/// Outlives its chat, and its folder.
/// </summary>
/// <param name="Id">The conversation.</param>
/// <param name="Cwd">Where it goes on: its thread's folder, or the one the user chose when that was gone.</param>
/// <param name="Checkout">The main folder of its project.</param>
internal sealed record ClaudeConversationLink(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("checkout")] string Checkout)
{
    /// <summary>The conversation this thread or copy came from.</summary>
    [JsonPropertyName("parent")] public string? Parent { get; init; }
    /// <summary>Its worktree, the branch and the commit that began at; null when it has none of its own.</summary>
    [JsonPropertyName("root")] public string? Root { get; init; }
    [JsonPropertyName("branch")] public string? Branch { get; init; }
    [JsonPropertyName("baseSha")] public string? BaseSha { get; init; }
    /// <summary>What the user calls it; null: its own title.</summary>
    [JsonPropertyName("name")] public string? Name { get; init; }
}

/// <summary>The links of this host's conversations, each a small file of its own (kind <c>claude-links</c>). Without a store: in memory.</summary>
internal sealed class ClaudeConversationLinks
{
    public const string Kind = "claude-links";

    private readonly TranscriptStore? _store;
    private readonly ConcurrentDictionary<string, ClaudeConversationLink> _byId = new(StringComparer.OrdinalIgnoreCase);

    public ClaudeConversationLinks(TranscriptStore? store)
    {
        _store = store;
        if (store is null) return;
        try
        {
            foreach (var kept in store.LoadAll(Kind))
                if (kept.Lines.Select(FromLine).OfType<ClaudeConversationLink>().LastOrDefault() is { } link) _byId[link.Id] = link;
        }
        // Unread, the threads stand at the top level and go by their own file's folder: worse to look at, never wrong.
        catch (Exception ex) { RpcErrorScrub.LogFault("claude conversation links", ex); }
    }

    public ClaudeConversationLink? Get(string id) => _byId.GetValueOrDefault(id);

    public IReadOnlyCollection<ClaudeConversationLink> All() => [.. _byId.Values];

    /// <summary>Known at once; the task ends when it is on disk, and throws when it could not be put there.</summary>
    public Task SaveAsync(ClaudeConversationLink link)
    {
        if (_byId.TryGetValue(link.Id, out var known) && known == link) return Task.CompletedTask;
        _byId[link.Id] = link;
        return _store is null ? Task.CompletedTask
            : _store.ResetAsync(Kind, link.Id, new TranscriptHeader { DaemonInstanceId = SessionServer.InstanceId }, [JsonSerializer.Serialize(link)]);
    }

    /// <summary>It goes on in the folder <paramref name="link"/> names, under the name it has by now: starting it took a while.</summary>
    public Task MoveToAsync(ClaudeConversationLink link) => SaveAsync(link with { Name = Get(link.Id)?.Name });

    /// <summary>A conversation that never came to be.</summary>
    public Task ForgetAsync(string id)
        => _byId.TryRemove(id, out _) && _store is not null ? _store.DeleteAsync(Kind, id) : Task.CompletedTask;

    private static ClaudeConversationLink? FromLine(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<ClaudeConversationLink>(line) is { Cwd: not null, Checkout: not null } link
                && ClaudeTurnTail.IsUuid(link.Id) ? link : null;
        }
        catch (JsonException) { return null; }
    }
}
