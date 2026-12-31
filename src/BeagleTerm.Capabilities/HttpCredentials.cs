using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeagleTerm.Capabilities;

/// <summary>
/// THE rule for which parts of an HTTP request definition are credentials, and what becomes of a
/// typed one when the definition is written down. One copy, asked by every place that persists a
/// request: the daemon's collection store, the daemon's desktop layout and the GUI's own layout
/// (an <c>httpRequest</c> panel's attachment payload), and copy-as-curl's redaction.
///
/// <para>
/// <b>Persisted means blanked.</b> A typed value in an <c>Authorization</c>, <c>Proxy-Authorization</c>
/// or <c>Cookie</c> header (and the other credential headers below, and an API key's own header), a
/// basic-auth password, a bearer token, an API key value, or the password in a URL's userinfo is
/// written as empty and marked <c>redacted</c>, and the request lists it in
/// <see cref="HttpRequestSpec.RedactedFields"/> so the panel can say what to re-enter. A value made
/// only of references — <c>{{secret:NAME}}</c> (resolved on the host at send time, never stored) or an
/// environment's <c>{{name}}</c> — is a name, not a credential, and is kept verbatim, with the
/// scheme word around it (<c>Bearer {{secret:GH}}</c>) and a cookie's own names (<c>sid={{secret:S}}</c>).
/// </para>
/// </summary>
public static partial class HttpCredentials
{
    /// <summary>The <c>widgetKind</c> of an HTTP request panel's attachment payload.</summary>
    public const string PanelWidgetKind = "httpRequest";

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "Api-Key", "X-Auth-Token",
    };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\{\{\s*(secret:)?[A-Za-z_][A-Za-z0-9_.\-]{0,127}\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    [GeneratedRegex(@"^\s*(Bearer|Basic|Token|Digest|Negotiate)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^\s*([A-Za-z][A-Za-z0-9+.\-]*://)?", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingScheme();

    [GeneratedRegex(@"(^|;)\s*[^=;\s]+\s*=", RegexOptions.CultureInvariant)]
    private static partial Regex CookieName();

    /// <summary>A header whose value is a credential: the fixed set, or the API key's own header.</summary>
    public static bool IsSensitiveHeader(string name, HttpAuthSpec? auth = null) =>
        SensitiveHeaders.Contains(name)
        || (auth is { Type: HttpAuthTypes.ApiKey } && string.Equals(auth.KeyName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Nothing typed to blank: empty, or only references (with a scheme word or cookie names around them).
    /// </summary>
    public static bool HoldsNoTypedCredential(string? value, bool cookie = false)
    {
        if (string.IsNullOrEmpty(value)) return true;
        var rest = Reference().Replace(value, "");
        if (rest.Length == value.Length) return false; // no reference at all: it is typed
        rest = Scheme().Replace(rest, "");
        if (cookie) rest = CookieName().Replace(rest, ";");
        return rest.Replace(";", "").Trim().Length == 0;
    }

    /// <summary>The definition as it may be written down. <see cref="HttpRequestSpec.RedactedFields"/> says what was blanked.</summary>
    public static HttpRequestSpec ForPersistence(HttpRequestSpec request)
    {
        // What an earlier persist blanked and the user has not yet re-entered stays listed: a restored
        // panel re-persists its (still blank) definition, and the notice must survive that.
        var fields = new List<string>(request.RedactedFields ?? []);
        var auth = request.Auth ?? new HttpAuthSpec();

        var headers = (request.Headers ?? []).Select(h =>
        {
            if (!IsSensitiveHeader(h.Name, auth)) return h;
            var cookie = h.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || h.Name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase);
            if (HoldsNoTypedCredential(h.Value, cookie)) return h;
            Note(fields, $"{h.Name} header");
            return h with { Value = "", Redacted = true };
        }).ToList();

        var redactedAuth = auth;
        if (auth.Type == HttpAuthTypes.Basic && !HoldsNoTypedCredential(auth.Password))
        {
            redactedAuth = redactedAuth with { Password = "", Redacted = true };
            Note(fields, "Basic password");
        }
        if (auth.Type == HttpAuthTypes.Bearer && !HoldsNoTypedCredential(auth.Token))
        {
            redactedAuth = redactedAuth with { Token = "", Redacted = true };
            Note(fields, "Bearer token");
        }
        if (auth.Type == HttpAuthTypes.ApiKey && !HoldsNoTypedCredential(auth.KeyValue))
        {
            redactedAuth = redactedAuth with { KeyValue = "", Redacted = true };
            Note(fields, "API key value");
        }
        // A field of an auth type that is not selected still holds what was typed into it.
        if (auth.Type != HttpAuthTypes.Basic && !HoldsNoTypedCredential(auth.Password)) redactedAuth = redactedAuth with { Password = null };
        if (auth.Type != HttpAuthTypes.Bearer && !HoldsNoTypedCredential(auth.Token)) redactedAuth = redactedAuth with { Token = null };
        if (auth.Type != HttpAuthTypes.ApiKey && !HoldsNoTypedCredential(auth.KeyValue)) redactedAuth = redactedAuth with { KeyValue = null };

        var url = WithoutUserinfoPassword(request.Url ?? "", out var urlRedacted);
        if (urlRedacted) Note(fields, "URL password");

        return request with
        {
            Url = url,
            Headers = headers,
            Auth = redactedAuth,
            RedactedFields = fields.Count == 0 ? null : fields,
        };
    }

    private static void Note(List<string> fields, string field)
    {
        if (!fields.Contains(field)) fields.Add(field);
    }

    /// <summary>
    /// <c>https://user:pass@host/…</c> → <c>https://user@host/…</c>, unless the password is only references.
    /// A password with an unencoded <c>/</c>, <c>?</c> or <c>#</c> makes the URL invalid; it is left out all the same.
    /// </summary>
    public static string WithoutUserinfoPassword(string url, out bool redacted)
    {
        redacted = false;
        // A reference holds a ':' of its own, so positions are found with references blotted out.
        var text = Reference().Replace(url, m => new string('_', m.Length));
        var start = LeadingScheme().Match(text).Length;
        var end = text.IndexOfAny(['/', '?', '#'], start);
        if (end < 0) end = text.Length;
        var colon = text.IndexOf(':', start, end - start);
        if (colon < 0 || text[start] == '[') return url; // no userinfo password, or an IPv6 host
        var at = text.LastIndexOf('@', end - 1, end - start);
        if (at < 0)
        {
            // host:port, unless what follows the colon can't be a port: then the authority was cut inside a password.
            var port = url[(colon + 1)..end];
            if (port.All(char.IsAsciiDigit) || HoldsNoTypedCredential(port)) return url;
            at = text.LastIndexOf('@');
        }
        if (at < colon || HoldsNoTypedCredential(url[(colon + 1)..at])) return url;
        redacted = true;
        return url[..colon] + url[at..];
    }

    /// <summary>
    /// A desktop attachment payload as it may be stored. An <c>httpRequest</c> panel's payload carries
    /// its definition as a JSON string (<c>args.request</c>); that definition is put through
    /// <see cref="ForPersistence"/>. A definition that cannot be read is dropped rather than stored
    /// unchecked (the panel then does not come back, which loses nothing it could not re-create).
    /// Every other payload is returned as it came.
    /// </summary>
    public static string? ForPersistedPanelPayload(string? payload)
    {
        if (string.IsNullOrEmpty(payload) || !payload.Contains(PanelWidgetKind, StringComparison.Ordinal)) return payload;
        JsonObject? root;
        try { root = JsonNode.Parse(payload) as JsonObject; }
        catch (JsonException) { return payload; }
        if (root?["widgetKind"] is not JsonValue kindValue || !kindValue.TryGetValue<string>(out var kind) || kind != PanelWidgetKind)
            return payload;
        if (root["args"] is not JsonObject args || args["request"] is not JsonValue raw || !raw.TryGetValue<string>(out var text))
            return payload;
        try
        {
            var spec = JsonSerializer.Deserialize<HttpRequestSpec>(text, Json);
            if (spec is null) throw new JsonException();
            args["request"] = JsonSerializer.Serialize(ForPersistence(spec), Json);
        }
        catch (JsonException)
        {
            args.Remove("request");
        }
        return root.ToJsonString();
    }
}
