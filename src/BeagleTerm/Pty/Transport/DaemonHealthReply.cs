using System.Text.Json;

namespace BeagleTerm.Pty.Transport;

/// <summary>What a daemon's <c>health</c> reply said, read without trusting its shape.</summary>
internal enum DaemonHealthVerdict
{
    /// <summary><c>status: "ok"</c>.</summary>
    Ready,
    /// <summary>A status other than <c>ok</c>: the daemon answered and said it is not ready.</summary>
    NotReady,
    /// <summary>No object, or no string <c>status</c>: a health shape this client does not know.</summary>
    Malformed,
}

/// <summary>
/// The one reader of a <c>health</c> result. The local bridge read it with
/// <c>GetProperty("status")</c>, which throws <see cref="KeyNotFoundException"/> on a reply
/// without one (and <see cref="InvalidOperationException"/> on a non-object), so a daemon speaking
/// an unknown health shape surfaced as an unclassified crash of the connect; the remote verify had
/// its own defensive copy and still called <c>GetString()</c> on a <c>reason</c> of any kind.
/// </summary>
internal readonly record struct DaemonHealthReply(
    DaemonHealthVerdict Verdict, string? Status, string? Reason, string? InstanceId, string Raw)
{
    public static DaemonHealthReply Read(JsonElement? result)
    {
        var raw = result?.ToString() ?? "null";
        if (result is not { ValueKind: JsonValueKind.Object } r)
            return new(DaemonHealthVerdict.Malformed, null, null, null, raw);

        var status = StringOrNull(r, "status");
        var instanceId = StringOrNull(r, "instanceId");
        if (status is null)
            return new(DaemonHealthVerdict.Malformed, null, null, instanceId, raw);

        return status == "ok"
            ? new(DaemonHealthVerdict.Ready, status, null, instanceId, raw)
            : new(DaemonHealthVerdict.NotReady, status, StringOrNull(r, "reason") ?? "unknown", instanceId, raw);
    }

    private static string? StringOrNull(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}

/// <summary>A daemon answered <c>health</c> with something other than ready: a typed refusal, never a parse crash.</summary>
internal sealed class DaemonHealthRefusedException(DaemonHealthReply reply, string message)
    : InvalidOperationException(message)
{
    public DaemonHealthReply Reply { get; } = reply;
}
