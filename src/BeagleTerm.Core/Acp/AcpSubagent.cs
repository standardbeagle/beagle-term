using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// What an agent marks as said by a subagent it started. ACP has no field for it; GitHub Copilot CLI (1.0.129) names the subagent in
/// <c>_meta["github.com/copilot"].agentId</c> of each chunk, and leaves it out of its own.
/// </summary>
internal static class AcpSubagent
{
    public static bool Said(JsonElement update)
        => update.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("github.com/copilot", out var copilot) && copilot.ValueKind == JsonValueKind.Object
            && copilot.TryGetProperty("agentId", out var id) && id.ValueKind == JsonValueKind.String;
}
