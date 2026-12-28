using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>The machine-readable <c>data.reason</c> of a daemon's refusal, or null.</summary>
internal static class RefusalReason
{
    public static string? Of(JsonRpcError refusal)
        => refusal.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
            && r.GetString() is { Length: > 0 and <= 32 } reason ? reason : null;
}
