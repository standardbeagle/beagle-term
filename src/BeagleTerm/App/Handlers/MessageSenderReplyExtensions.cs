using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The uniform reply shape for correlated frontend requests: <c>{method}:result</c> on success,
/// <c>{method}:error</c> on failure, both echoing every id the request carried.
///
/// <para>
/// Handlers used to hand-roll this, and the divergence was load-bearing rather than cosmetic:
/// <c>git:*</c> echoes correlationId only when the frontend sent one (it never does), <c>db:*</c>
/// echoes correlationId but not sessionManagerId, <c>file:*</c> echoes requestId only. A frontend
/// that wants one generic "await this request" helper cannot exist until the reply shape is the
/// same everywhere, which is what these extensions buy.
/// </para>
///
/// <para>
/// Result event names stay derivable from the request name (<c>{method}:result</c>) so neither
/// side needs a lookup table. Existing bespoke names (<c>filetree:listResult</c>,
/// <c>git:commitDetailData</c>) are still reachable via the explicit <paramref name="type"/>
/// overloads while they migrate.
/// </para>
/// </summary>
internal static class MessageSenderReplyExtensions
{
    /// <summary>Sends <c>{method}:result</c> with <paramref name="fields"/> plus the request's ids.</summary>
    public static void Reply(this MessageSender sender, string method, RequestIds ids,
        IDictionary<string, object?>? fields = null)
        => sender.ReplyAs(ResultType(method), ids, fields);

    /// <summary>Sends <c>{method}:error</c> carrying <paramref name="error"/> plus the request's ids.</summary>
    public static void ReplyError(this MessageSender sender, string method, RequestIds ids, string error)
        => sender.ReplyErrorAs(ErrorType(method), ids, error);

    /// <summary>As <see cref="ReplyError(MessageSender, string, RequestIds, string)"/>, with the <c>code</c> the page acts on.</summary>
    public static void ReplyError(this MessageSender sender, string method, RequestIds ids, string error, string code)
        => sender.ReplyAs(ErrorType(method), ids, new Dictionary<string, object?> { ["error"] = error, ["code"] = code });

    /// <summary>As <see cref="Reply"/> but with an explicit message type, for legacy event names.</summary>
    public static void ReplyAs(this MessageSender sender, string type, RequestIds ids,
        IDictionary<string, object?>? fields = null)
    {
        var payload = fields is null
            ? new Dictionary<string, object?>(StringComparer.Ordinal)
            : new Dictionary<string, object?>(fields, StringComparer.Ordinal);
        ids.MergeInto(payload);
        sender.Send(type, payload);
    }

    /// <summary>As <see cref="ReplyError"/> but with an explicit message type.</summary>
    public static void ReplyErrorAs(this MessageSender sender, string type, RequestIds ids, string error)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = error };
        ids.MergeInto(payload);
        sender.Send(type, payload);
    }

    /// <summary>
    /// Flattens a capability/RPC result object into reply fields. An object's properties become
    /// top-level fields (so <c>{ entries: [...] }</c> arrives as <c>entries</c>, not
    /// <c>result.entries</c>); a scalar or array lands under <c>result</c>.
    /// </summary>
    public static Dictionary<string, object?> Flatten(JsonElement? value)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (value is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var property in obj.EnumerateObject())
                fields[property.Name] = property.Value.Clone();
        }
        else if (value is { } scalar)
        {
            fields["result"] = scalar.Clone();
        }
        return fields;
    }

    public static string ResultType(string method) => $"{method}:result";

    public static string ErrorType(string method) => $"{method}:error";
}
