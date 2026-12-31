using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer.PromptCache;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What ACP chats report for the prompt-cache board: when a turn's model last said something, and the context's fill
/// (<c>usage_update.used</c>). The protocol has no cache lifetime, so none is stated.
/// </summary>
internal sealed partial class AcpRpcHandler
{
    private sealed record Reply(DateTime? At, long? ContextTokens);

    private readonly ConcurrentDictionary<string, Reply> _replies = new(StringComparer.Ordinal);

    /// <summary>The clock replies are dated by; a test's own.</summary>
    internal TimeProvider ReplyClock { get; set; } = TimeProvider.System;

    private void TrackReplies()
    {
        // Only within a turn: a resumed chat plays its old conversation back through the same events.
        void Said(string sid)
        {
            if (!_acp.IsTurnInFlight(sid)) return;
            var at = ReplyClock.GetUtcNow().UtcDateTime;
            _replies.AddOrUpdate(sid, _ => new(at, null), (_, was) => was with { At = at });
        }
        Action<string, string> onText = (sid, _) => Said(sid);
        Action<string, string, string, string> onTool = (sid, _, _, _) => Said(sid);
        Action<string, string, JsonElement> onUpdate = (sid, kind, update) =>
        {
            if (kind != "usage_update" || update.ValueKind != JsonValueKind.Object || !update.TryGetProperty("used", out var used)
                || used.ValueKind != JsonValueKind.Number || !used.TryGetInt64(out var tokens) || tokens <= 0) return;
            _replies.AddOrUpdate(sid, _ => new(null, tokens), (_, was) => was with { ContextTokens = tokens });
        };
        Action<string, int?> onExit = (sid, code) => _replies.TryRemove(sid, out _);
        _tracker.Track(() => _acp.DeltaReceived += onText, () => _acp.DeltaReceived -= onText);
        _tracker.Track(() => _acp.ReasoningDeltaReceived += onText, () => _acp.ReasoningDeltaReceived -= onText);
        _tracker.Track(() => _acp.ToolExecutionStarted += onTool, () => _acp.ToolExecutionStarted -= onTool);
        _tracker.Track(() => _acp.SessionUpdateReceived += onUpdate, () => _acp.SessionUpdateReceived -= onUpdate);
        _tracker.Track(() => _acp.SessionExited += onExit, () => _acp.SessionExited -= onExit);
    }

    /// <summary>The running chats that have replied, under the id their posts carry.</summary>
    internal IEnumerable<PromptCacheBoard.Agent> PromptCacheAgents()
    {
        foreach (var (sid, reply) in _replies)
            if (reply.At is { } at && ChatProcessIdOf(sid) is { } id)
                yield return new(id, _acp.IsTurnInFlight(sid) && _acp.PendingPermissionRequestIds(sid).Count == 0,
                    new PromptCacheFacts(at, reply.ContextTokens, Lifetime: null, PromptCacheStatus.OtherLongest));
    }
}
