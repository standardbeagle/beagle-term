using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeagleTerm.Capabilities;

/// <summary>
/// THE rule for which parts of an HTTP request definition are credentials, and what becomes of a
/// typed one when the definition leaves the request panel. One copy, asked by every place that
/// persists a request (the daemon's collection store, the daemon's desktop layout and the GUI's own
/// layout: an <c>httpRequest</c> panel's attachment payload), by copy-as-curl, by the history and by the
/// environments a request takes its variables from.
///
/// <para>
/// A credential is a basic-auth password, a bearer token, an API key value, the password in a URL's
/// userinfo, a cookie header, and any value whose NAME says so (token, key, secret, password,
/// signature, auth …): a header, a query parameter (in the URL or the table), a form field, a pair of
/// a url-encoded body, a property of a JSON body. Free text, and a value under a name that says
/// nothing, is kept: a saved request must still be the request.
/// </para>
/// <para>
/// A value made only of references — <c>{{secret:NAME}}</c> (resolved on the host at send time, never
/// stored) or an environment's <c>{{name}}</c> — is a name, not a credential, and is kept verbatim, with
/// the scheme word around it (<c>Bearer {{secret:GH}}</c>) and a cookie's own names (<c>sid={{secret:S}}</c>).
/// </para>
/// </summary>
public static partial class HttpCredentials
{
    /// <summary>The <c>widgetKind</c> of an HTTP request panel's attachment payload.</summary>
    public const string PanelWidgetKind = "httpRequest";

    /// <summary>What a withheld value reads as where a request is shown.</summary>
    public const string Placeholder = "REDACTED";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\{\{\s*(secret:)?[A-Za-z_][A-Za-z0-9_.\-]{0,127}\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    [GeneratedRegex(@"^\s*(Bearer|Basic|Token|Digest|Negotiate)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^\s*([A-Za-z][A-Za-z0-9+.\-]*://)?", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingScheme();

    /// <summary>A variable can hold any text: a URL starts with its scheme, or is <c>user:password@host</c> and no <c>mailto:</c> or the like.</summary>
    [GeneratedRegex(@"^\s*(?:[A-Za-z][A-Za-z0-9+.\-]*://|(?!(?i:mailto|acct|sips?|xmpp|urn|tel):)[^\s:/@""]+:[^\s@]+@[^\s@]+\s*$)", RegexOptions.CultureInvariant)]
    private static partial Regex UrlStart();

    [GeneratedRegex(@"(^|;)\s*[^=;\s]+\s*=", RegexOptions.CultureInvariant)]
    private static partial Regex CookieName();

    /// <summary>Loose on purpose: a value it takes too much is entered again.</summary>
    [GeneratedRegex(@"(?i:token|secret|passw|passphrase|passcode|pwd|signature|cred(?:s|ential)|bearer|jwt|session[-_.]?id)"
        + @"|(?i:key(?!word|board|frame|stroke))|(?i:auth(?!or(?!i[sz])))"
        + @"|(?i:pass)(?![A-Za-z])|(?<![A-Za-z])(?i:sig|sid|otp|pin)(?![A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex CredentialName();

    /// <summary>JSON read loosely (a template's bare <c>{{name}}</c> is no JSON): a reference, a string, a number, a word, punctuation.</summary>
    [GeneratedRegex(@"(?<reference>\{\{\s*(?:secret:)?[A-Za-z_][A-Za-z0-9_.\-]{0,127}\s*\}\})"
        + @"|(?<quoted>""(?<text>(?>[^""\\]*(?:\\.[^""\\]*)*))(?:""|\\?\z))|(?<number>-?[0-9][0-9A-Za-z.+\-]*)|[A-Za-z_]\w*|[{}\[\],]",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex JsonPart();

    private static bool IsCookie(string header) =>
        header.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || header.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the name says that its value is a credential; a reference in it says nothing.</summary>
    private static bool NamesCredential(string name) => CredentialName().IsMatch(Reference().Replace(name, ""));

    /// <summary><c>max_tokens: 100</c> counts tokens, and is none.</summary>
    private static bool IsCount(string name, string value) =>
        name.EndsWith("tokens", StringComparison.OrdinalIgnoreCase) && value.Length > 0 && value.All(char.IsAsciiDigit);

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

    /// <summary>
    /// The definition as it may be written down: a credential is empty and marked <c>redacted</c>, and
    /// <see cref="HttpRequestSpec.RedactedFields"/> says which, so the panel can say what to re-enter.
    /// </summary>
    public static HttpRequestSpec ForPersistence(HttpRequestSpec request) => Withhold(request, "");

    /// <summary>The definition as it is shown: <see cref="Placeholder"/> where a credential was typed.</summary>
    public static HttpRequestSpec ForDisplay(HttpRequestSpec request) => Withhold(request, Placeholder) with { RedactedFields = null };

    /// <summary>
    /// The definition for a caller that needs no values: names and references, and <see cref="Placeholder"/>
    /// for every other header, query, field and body value, whatever its name.
    /// </summary>
    public static HttpRequestSpec NamesOnly(HttpRequestSpec request) =>
        Withhold(request, Placeholder, everyValue: true) with { RedactedFields = null };

    /// <summary>
    /// The environment as it may be written down, and as the window is given it: a variable that holds a
    /// typed credential is empty and marked <c>redacted</c>.
    /// </summary>
    public static HttpEnvironment ForPersistence(HttpEnvironment environment) =>
        Blanked(environment, v => TypedCredentials(v.Name, v.Value).Count > 0);

    /// <summary>The environment for a caller that needs no values: names and references.</summary>
    public static HttpEnvironment NamesOnly(HttpEnvironment environment) =>
        Blanked(environment, v => !HoldsNoTypedCredential(v.Value, IsCookie(v.Name)));

    // A file written by hand can hold a null anywhere.
    private static HttpEnvironment Blanked(HttpEnvironment environment, Func<HttpKeyValue, bool> withheld) => environment with
    {
        Variables = (environment.Variables ?? []).Where(v => v is not null)
            .Select(v => v with { Name = v.Name ?? "", Value = v.Value ?? "" })
            .Select(v => withheld(v) ? v with { Value = "", Redacted = true } : v with { Redacted = v.Redacted && v.Value.Length == 0 })
            .ToList(),
    };

    /// <summary>
    /// The credentials typed into an environment's variable, each as it can come back in a response: the
    /// whole value when the name says it is one, and what a URL holds (its password, a query parameter
    /// named like one). Empty when there is none.
    /// </summary>
    public static IReadOnlyList<string> TypedCredentials(string name, string value)
    {
        var typed = new List<string>();
        var cookie = IsCookie(name);
        if ((cookie || NamesCredential(name)) && !IsCount(name, value) && !HoldsNoTypedCredential(value, cookie))
        {
            typed.Add(value);
            typed.Add(Scheme().Replace(value, "").Trim());
            // A server can send its cookies back one by one. A short one is a setting (theme=1), and would be masked all over the response.
            if (cookie) typed.AddRange(value.Split(';').Select(pair => pair[(pair.IndexOf('=') + 1)..].Trim()).Where(v => v.Length >= 8 && !HoldsNoTypedCredential(v)));
        }
        var url = UrlStart().IsMatch(value) ? value : value.IndexOfAny(['?', '#']) is >= 0 and var query ? value[query..] : "";
        Withhold(new HttpRequestSpec { Url = url }, "", typed: typed);
        return typed.Concat(typed.Select(Uri.UnescapeDataString)).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <param name="typed">Takes each value that is withheld.</param>
    private static HttpRequestSpec Withhold(HttpRequestSpec request, string with, bool everyValue = false, List<string>? typed = null)
    {
        // What an earlier persist blanked and the user has not yet re-entered stays listed: a restored
        // panel re-persists its (still blank) definition, and the notice must survive that.
        var fields = new List<string>(request.RedactedFields ?? []);
        var mark = with.Length == 0;
        var auth = request.Auth ?? new HttpAuthSpec();
        var body = request.Body ?? new HttpBodySpec();

        var noted = new HashSet<string>(fields, StringComparer.Ordinal);
        void Note(string field)
        {
            if (noted.Add(field)) fields.Add(field);
        }

        string Withheld(string value, string field, bool cookie = false)
        {
            if (HoldsNoTypedCredential(value, cookie)) return value;
            Note(field);
            typed?.Add(value);
            return with;
        }

        bool IsCredential(string name, string value) =>
            everyValue || (NamesCredential(name) && !IsCount(name, value))
            || (auth.Type == HttpAuthTypes.ApiKey && string.Equals(auth.KeyName, name, StringComparison.OrdinalIgnoreCase));

        // A space may be written as + or %20 here, also the one behind a scheme word.
        string WithheldEncoded(string value, string field) =>
            HoldsNoTypedCredential(value.Replace('+', ' ').Replace("%20", " ", StringComparison.Ordinal)) ? value : Withheld(value, field);

        string Pair(string pair, string kind)
        {
            var at = pair.IndexOf('=');
            if (at < 0) return everyValue ? WithheldEncoded(pair, kind) : pair;
            var name = Uri.UnescapeDataString(pair[..at]);
            var value = pair[(at + 1)..];
            return IsCredential(name, value) ? pair[..(at + 1)] + WithheldEncoded(value, $"{Label(name)} {kind}") : pair;
        }

        // name=value&…: a URL's query and fragment, a url-encoded body.
        string Pairs(string text, string kind, string separators)
        {
            var result = new StringBuilder(text.Length);
            for (var from = 0; from <= text.Length;)
            {
                var length = text.AsSpan(from).IndexOfAny(separators);
                var end = length < 0 ? text.Length : from + length;
                result.Append(Pair(text[from..end], kind));
                if (end < text.Length) result.Append(text[end]);
                from = end + 1;
            }
            return result.ToString();
        }

        List<HttpKeyValue> Rows(List<HttpKeyValue>? rows, Func<string, string, string> value) => (rows ?? []).Where(row => row is not null).Select(row =>
        {
            var (name, typed) = (row.Name ?? "", row.Value ?? "");
            var kept = value(name, typed);
            return kept == typed ? row with { Name = name, Value = typed } : row with { Name = name, Value = kept, Redacted = mark };
        }).ToList();

        // A word without '=' is a row's name: for a caller that gets no values it is one.
        List<HttpKeyValue> Named(List<HttpKeyValue> rows, string kind) =>
            everyValue ? rows.Select(row => row.Value.Length == 0 ? row with { Name = Withheld(row.Name, kind) } : row).ToList() : rows;

        var headers = Rows(request.Headers, (name, value) =>
            IsCookie(name) || IsCredential(name, value) ? Withheld(value, $"{Label(name)} header", IsCookie(name)) : value);

        // A field of an auth type that is not selected still holds what was typed into it: it is dropped.
        string? Auth(string? value, string type, string field)
        {
            if (HoldsNoTypedCredential(value)) return value;
            return auth.Type == type ? Withheld(value!, field) : null;
        }
        var safeAuth = auth with
        {
            Password = Auth(auth.Password, HttpAuthTypes.Basic, "Basic password"),
            Token = Auth(auth.Token, HttpAuthTypes.Bearer, "Bearer token"),
            KeyValue = Auth(auth.KeyValue, HttpAuthTypes.ApiKey, "API key value"),
        };
        var selected = (HttpAuthSpec a) => a.Type switch
        {
            HttpAuthTypes.Basic => a.Password,
            HttpAuthTypes.Bearer => a.Token,
            HttpAuthTypes.ApiKey => a.KeyValue,
            _ => null,
        };
        if (mark && selected(safeAuth) != selected(auth)) safeAuth = safeAuth with { Redacted = true };

        var url = WithoutUserinfoPassword(request.Url ?? "", out var password);
        if (password is not null)
        {
            Note("URL password");
            typed?.Add(password);
        }
        if (url.IndexOfAny(['?', '#']) is >= 0 and var start) url = url[..(start + 1)] + Pairs(url[(start + 1)..], QueryKind, "&#");
        // A row goes out as it is written, so its value can hold more pairs, or the URL's fragment.
        var query = Named(Rows(request.Query, (name, value) =>
            IsCredential(Uri.UnescapeDataString(name), value) ? WithheldEncoded(value, $"{Label(Uri.UnescapeDataString(name))} {QueryKind}")
            : value.IndexOfAny(['&', '#']) is >= 0 and var cut ? value[..cut] + Pairs(value[cut..], QueryKind, "&#")
            : value), QueryKind);

        var contentType = headers.LastOrDefault(h => h.Enabled && h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value ?? body.ContentType;
        var text = body.Text;
        if (!string.IsNullOrEmpty(text))
        {
            if (everyValue) text = Withheld(text, "body");
            else if (body.Mode == HttpBodyModes.Json || IsJson(text, contentType)) text = JsonText(text, Withheld);
            // No type is curl's own for -d, which is url-encoded; markup is not.
            else if (string.IsNullOrEmpty(contentType) ? !text.AsSpan().TrimStart().StartsWith("<") : contentType.Contains("urlencoded", StringComparison.OrdinalIgnoreCase))
                text = Pairs(text, BodyKind, "&");
        }
        var bodyFields = Named(Rows(body.Fields, (name, value) => IsCredential(name, value) ? Withheld(value, $"{Label(name)} {BodyKind}") : value), BodyKind);

        return request with
        {
            Url = url,
            Query = query,
            Headers = headers,
            Body = body with { Text = text, Fields = bodyFields },
            Auth = safeAuth,
            RedactedFields = fields.Count == 0 ? null : fields,
        };
    }

    private const string QueryKind = "query parameter", BodyKind = "body field";

    /// <summary>A name as the user is told it: a long one is cut.</summary>
    private static string Label(string name) => name.Length <= 100 ? name : name[..100] + "…";

    /// <summary>By its type, or by its first character: curl's <c>-d</c> sends JSON as url-encoded unless a header says otherwise.</summary>
    private static bool IsJson(string text, string? contentType)
    {
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true) return true;
        var start = text.Length - text.AsSpan().TrimStart().Length;
        if (start == text.Length || text[start] is not ('{' or '[')) return false;
        // [name]=value is a form's.
        if (text[start] == '[' && text.AsSpan(start + 1).TrimStart() is not ['{' or '[' or ']' or '"' or '-' or (>= '0' and <= '9'), ..]) return false;
        var reference = Reference().Match(text, start);
        return !reference.Success || reference.Index != start;
    }

    /// <summary>
    /// JSON with every string and number under a credential's name, at any depth, put through
    /// <paramref name="withheld"/> (the value, what it is called). Everything else keeps its place and layout.
    /// </summary>
    private static string JsonText(string text, Func<string, string, bool, string> withheld)
    {
        var result = new StringBuilder(text.Length);
        var copied = 0;
        // What a value belongs to: the nearest name, whether that or one around it names a credential, and whether only it does.
        var around = new Stack<(string Name, bool Credential, bool MayCount)>();
        (string Name, bool Credential, bool MayCount) inside = ("", false, false), at = inside;
        foreach (Match part in JsonPart().Matches(text))
        {
            switch (part.Value[0])
            {
                case '{' or '[' when !part.Groups["reference"].Success:
                    around.Push(inside);
                    inside = at = at with { MayCount = false };
                    continue;
                case '}' or ']':
                    at = inside = around.Count > 0 ? around.Pop() : ("", false, false);
                    continue;
                case ',':
                    at = inside;
                    continue;
            }
            var quoted = part.Groups["quoted"].Success;
            if (!quoted && !part.Groups["number"].Success) continue;
            var value = quoted ? part.Groups["text"].Value : part.Value;
            if (quoted && text.AsSpan(part.Index + part.Length).TrimStart() is [':', ..])
            {
                var name = Unescaped(part.Value, value);
                at = (Label(name), inside.Credential || NamesCredential(name), !inside.Credential && name.EndsWith("tokens", StringComparison.OrdinalIgnoreCase));
                continue;
            }
            if (!at.Credential || (at.MayCount && value.All(char.IsAsciiDigit))) continue;
            var kept = withheld(value, $"{at.Name} {BodyKind}", false);
            if (kept == value) continue;
            result.Append(text, copied, part.Index - copied).Append('"').Append(kept).Append('"');
            copied = part.Index + part.Length;
        }
        return copied == 0 ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    private static string Unescaped(string quoted, string plain)
    {
        if (!plain.Contains('\\')) return plain;
        try { return JsonSerializer.Deserialize<string>(quoted) ?? plain; }
        catch (JsonException) { return plain; }
    }

    /// <summary>
    /// <c>https://user:pass@host/…</c> → <c>https://user@host/…</c>, unless the password is only references.
    /// A password with an unencoded <c>/</c>, <c>?</c> or <c>#</c> makes the URL invalid; it is left out all the same.
    /// </summary>
    private static string WithoutUserinfoPassword(string url, out string? password)
    {
        password = null;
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
        password = url[(colon + 1)..at];
        return url[..colon] + url[at..];
    }

    /// <summary>
    /// A desktop attachment payload as it may be stored. An <c>httpRequest</c> panel's payload carries
    /// its definition as a JSON string (<c>args.request</c>); that definition is put through
    /// <see cref="ForPersistence(HttpRequestSpec)"/>. A definition that cannot be read is dropped rather than stored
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
