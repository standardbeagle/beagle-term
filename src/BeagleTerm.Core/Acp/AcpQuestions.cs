using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// An agent asking the user something in the middle of a turn: ACP <c>elicitation/create</c>.
/// Pure — the request in, the chat's payload out, the user's answer in, the agent's reply out — so
/// every rule is tested from the JSON agents actually send.
///
/// <para>
/// Probed 2026-12-12: codex-acp asks its <c>request_user_input</c> questions this way (plan mode),
/// and Antigravity its <c>ask_question</c> tool, both as a form of single-choice string fields with
/// an optional free-text "other" field. Neither asks at all unless the client advertised
/// <c>elicitation.form</c> at initialize: codex-acp answers its own question with nothing and goes
/// on, so before this an agent's question was silently skipped.
/// </para>
/// <para>
/// A question rides the permission path end to end — <see cref="AcpService"/> holds it among the
/// pending permissions and the chat receives it as an <c>acp.permissionRequest</c> with
/// <c>kind: "elicitation"</c>. That is deliberate: a question blocks the turn exactly as a permission
/// prompt does, so it needs everything that path already does — journaled for a reattach, restated
/// as still open by <c>acp.attached</c>, released by Stop, refused from a window that does not hold
/// the chat, and it raises the chat's "needs you" state.
/// </para>
/// </summary>
public static class AcpQuestions
{
    /// <summary>What this client tells the agent at <c>initialize</c>: it answers forms and URL requests.</summary>
    public static object ClientCapability => new { form = new { }, url = new { } };

    /// <summary>The reply that ends a question unanswered: Stop, close, the agent's exit, a released prompt.</summary>
    public static object Cancelled => new { action = "cancel" };

    /// <summary>
    /// What the chat is sent for one question, or the reply to give the agent at once when the
    /// question cannot be shown. A URL that is not http(s) is declined without being shown: the
    /// card offers to open it, and a <c>file:</c> or custom-scheme link is not something an agent
    /// should get the user to click.
    /// </summary>
    public static (string? ChatPayload, object? ImmediateReply) Prepare(string requestId, JsonElement? prm)
    {
        if (prm is not { ValueKind: JsonValueKind.Object } p)
            return (null, new { action = "decline" });

        var mode = GetString(p, "mode");
        var message = GetString(p, "message") ?? "The agent has a question.";
        var toolCallId = GetString(p, "toolCallId");

        if (mode == "url")
        {
            var url = GetString(p, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                return (null, new { action = "decline" });
            return (JsonSerializer.Serialize(new
            {
                requestId,
                kind = "elicitation",
                options = Array.Empty<object>(),
                toolCall = new { title = message, toolCallId },
                elicitation = new { mode, message, url = uri.AbsoluteUri, host = uri.Host },
            }), null);
        }

        if (mode != "form" || !p.TryGetProperty("requestedSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
            return (null, new { action = "decline" });

        return (JsonSerializer.Serialize(new
        {
            requestId,
            kind = "elicitation",
            options = Array.Empty<object>(),
            toolCall = new { title = message, toolCallId },
            elicitation = new { mode, message, requestedSchema = schema },
        }), null);
    }

    /// <summary>
    /// The reply to the agent for the user's answer. <c>accept</c> carries the form's content (an
    /// object, or nothing for a URL); <c>decline</c> and anything else carry none. An action the
    /// protocol does not have is read as a cancel rather than passed on.
    /// </summary>
    public static object Reply(AcpQuestionAnswer? answer, bool cancelled)
    {
        if (cancelled || answer is null) return Cancelled;
        return answer.Action switch
        {
            "accept" when answer.Content is { } content => new { action = "accept", content },
            "accept" => new { action = "accept" },
            "decline" => new { action = "decline" },
            _ => Cancelled,
        };
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
