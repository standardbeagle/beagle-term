using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Agents.Turns;

namespace BeagleTerm.Acp;

/// <summary>
/// What agents tell of the subagents they start. ACP has no field for any of it, so this is each agent's own way, read from
/// recorded sessions (<c>tests/fixtures</c>); what an agent does not tell stays null and is never guessed.
///
/// <list type="bullet">
///   <item><b>agy</b> (1.6.7): a call with <c>Role</c>, <c>Prompt</c> and <c>TypeName</c>, completed as soon as the subagent is
///   launched. Its end is not told. A call a subagent makes has the subagent's conversation in front of its id, which the
///   launching call does not name: that a subagent asks is known, which of several is not.</item>
///   <item><b>opencode</b>: a call with <c>subagent_type</c>, open until the subagent is done.</item>
///   <item><b>codex-acp</b>: <c>spawnAgent</c> with the prompt and the new thread's id, and the states of threads in later calls. No names.</item>
///   <item><b>GitHub Copilot CLI</b> (1.0.129): names the subagent in <c>_meta["github.com/copilot"].agentId</c> of what it says or does.</item>
/// </list>
/// </summary>
internal static partial class AcpSubagent
{
    private const int MaxNameChars = 120;
    private const int MaxTaskChars = 400;

    public static bool Said(JsonElement update)
        => update.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("github.com/copilot", out var copilot) && copilot.ValueKind == JsonValueKind.Object
            && copilot.TryGetProperty("agentId", out var id) && id.ValueKind == JsonValueKind.String;

    /// <summary>Whether a subagent made this call.</summary>
    public static bool Called(string toolCallId, JsonElement call) => Said(call) || AgyConversation().IsMatch(toolCallId);

    [GeneratedRegex("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}:", RegexOptions.CultureInvariant)]
    private static partial Regex AgyConversation();

    /// <summary>The subagent this call starts, or null.</summary>
    public static ChatSubagent? Started(JsonElement update)
    {
        if (!update.TryGetProperty("rawInput", out var raw) || raw.ValueKind != JsonValueKind.Object) return null;
        if (Str(raw, "TypeName") is { } type && Str(raw, "Prompt") is { } prompt)
            return new ChatSubagent(Clip(Str(raw, "Role"), MaxNameChars), Clip(prompt, MaxTaskChars), Clip(type, MaxNameChars), null);
        if (Str(raw, "subagent_type") is { } kind)
            return new ChatSubagent(Clip(Str(raw, "description"), MaxNameChars), Clip(Str(raw, "prompt"), MaxTaskChars), Clip(kind, MaxNameChars),
                ChatToolStatuses.Normalize(Str(update, "status")));
        if (Str(raw, "prompt") is { } task && raw.TryGetProperty("receiverThreadIds", out var threads) && threads.ValueKind == JsonValueKind.Array)
            return new ChatSubagent(null, Clip(task, MaxTaskChars), null, null,
                threads.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()).FirstOrDefault());
        return null;
    }

    /// <summary>What a call says of subagents started before, by the id their agent gave them (codex-acp).</summary>
    public static IEnumerable<(string AgentId, string State)> States(JsonElement update)
    {
        if (!update.TryGetProperty("rawInput", out var raw) || raw.ValueKind != JsonValueKind.Object
            || !raw.TryGetProperty("agentsStates", out var states) || states.ValueKind != JsonValueKind.Object) yield break;
        foreach (var agent in states.EnumerateObject().Take(50))
        {
            var state = agent.Value.ValueKind == JsonValueKind.Object ? Str(agent.Value, "status") : null;
            if (state switch
                {
                    "pendingInit" or "running" => ChatToolStatuses.InProgress,
                    "completed" => ChatToolStatuses.Completed,
                    "errored" => ChatToolStatuses.Failed,
                    "interrupted" or "shutdown" => ChatToolStatuses.Interrupted,
                    _ => null,
                } is { } known)
                yield return (agent.Name, known);
        }
    }

    private static string? Clip(string? s, int max)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length <= max ? t : t[..Cuts.Before(t, max)] + "…";

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
