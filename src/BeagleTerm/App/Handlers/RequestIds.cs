using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The identity fields an inbound frontend request may carry, parsed once, in one place.
///
/// <para>
/// Before this, every handler re-implemented the same <c>TryGetProperty(... ) &amp;&amp;
/// ValueKind == String</c> dance per field, and they disagreed: some treated an empty string as
/// present, some accepted <c>requestId</c> and some only <c>correlationId</c>, and several echoed
/// back a different subset of ids than they read. That divergence is what makes a reply land on
/// the wrong widget when two desktops run the same command.
/// </para>
///
/// <para>
/// <b>Empty is absent.</b> Every field normalises whitespace-only to null, because a blank id
/// compares equal to another blank id — the null===null hazard the <c>correlation-ids</c> rule
/// exists to prevent, just spelled with quotes.
/// </para>
/// </summary>
/// <param name="CorrelationId">Matches a reply to this request. See <see cref="RequestCorrelation"/>.</param>
/// <param name="SessionId">
/// Ambiguous by history: on <c>git:*</c>, <c>db:*</c> and <c>file:*</c> it is a session-manager
/// id; on <c>pty:*</c> it is a PTY session id. Handlers must not assume — see the
/// sessionId-vs-sessionManagerId bug class.
/// </param>
/// <param name="SessionManagerId">Unambiguous session-manager id (<c>sm:connect</c> assigns it).</param>
/// <param name="ExecutionId">Execution this request belongs to, when it has one.</param>
/// <param name="DesktopId">Desktop that issued the request, for layout-scoped operations.</param>
/// <param name="ProcessId">Frontend-side process id (<c>process.*</c> id-space).</param>
internal readonly record struct RequestIds(
    string? CorrelationId,
    string? SessionId,
    string? SessionManagerId,
    string? ExecutionId,
    string? DesktopId,
    string? ProcessId)
{
    public static RequestIds From(JsonElement payload) => new(
        RequestCorrelation.From(payload),
        String(payload, "sessionId"),
        String(payload, "sessionManagerId"),
        String(payload, "executionId"),
        String(payload, "desktopId"),
        String(payload, "processId"));

    /// <summary>
    /// The session-manager id to route on, preferring the unambiguous spelling. Handlers whose
    /// message family scopes to a session manager (git, filetree, db, file, sm) use this instead
    /// of picking one field and silently ignoring the other, which is how a request that named
    /// its session still ran against the local default.
    /// </summary>
    public string? RoutingSessionId => SessionManagerId ?? SessionId;

    /// <summary>
    /// Copies every present id onto an outbound payload without overwriting richer values the
    /// responder already set. This is what makes "echo the ids you were given" a single call
    /// rather than a per-handler checklist that drifts.
    /// </summary>
    public void MergeInto(IDictionary<string, object?> payload)
    {
        Set(payload, RequestCorrelation.Canonical, CorrelationId);
        // Echoed under both spellings so a call site still keyed on requestId keeps matching
        // while it migrates. Remove once no frontend reads requestId.
        Set(payload, RequestCorrelation.Legacy, CorrelationId);
        Set(payload, "sessionId", SessionId);
        Set(payload, "sessionManagerId", SessionManagerId);
        Set(payload, "executionId", ExecutionId);
        Set(payload, "desktopId", DesktopId);
        Set(payload, "processId", ProcessId);
    }

    private static void Set(IDictionary<string, object?> payload, string name, string? value)
    {
        if (value is not null && !payload.ContainsKey(name))
            payload[name] = value;
    }

    private static string? String(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        if (!payload.TryGetProperty(name, out var element)) return null;
        if (element.ValueKind != JsonValueKind.String) return null;
        var value = element.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
