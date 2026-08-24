using System.Text.Json;

namespace BeagleTerm.App;

/// <summary>
/// Extracts the request-correlation id from an inbound frontend payload.
///
/// <para>
/// Two spellings exist on the wire — <c>correlationId</c> (the spelling the
/// <c>correlation-ids</c> rule mandates, used by session/pty/db/filetree/process) and
/// <c>requestId</c> (used by file, sm:children, pty:resolveCommand, auth). They mean the same
/// thing: "match the reply to this request". Reading both in ONE place is what lets the rest of
/// the codebase stop caring which a given message happens to use, and is the migration seam —
/// call sites move to <c>correlationId</c> over time without a flag day.
/// </para>
///
/// <para>
/// Deliberately NOT merged with <see cref="Handlers.CorrelationTuple"/>: that one identifies the
/// <em>origin</em> of an unsolicited notification (which session/execution produced this output),
/// which is a routing key with a lifetime. This one identifies a single in-flight request and
/// dies with its reply.
/// </para>
/// </summary>
internal static class RequestCorrelation
{
    /// <summary>Canonical field name. New messages should use this one.</summary>
    public const string Canonical = "correlationId";

    /// <summary>Legacy alias, still accepted on both hops.</summary>
    public const string Legacy = "requestId";

    /// <summary>
    /// Returns the correlation id carried by <paramref name="payload"/>, or null when the request
    /// is fire-and-forget. Never returns an empty/whitespace string: a blank id would match a
    /// blank id, which is the same null===null hazard the correlation-ids rule exists to prevent.
    /// </summary>
    public static string? From(JsonElement payload)
        => Read(payload, Canonical) ?? Read(payload, Legacy);

    private static string? Read(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        if (!payload.TryGetProperty(name, out var element)) return null;
        if (element.ValueKind != JsonValueKind.String) return null;
        var value = element.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
