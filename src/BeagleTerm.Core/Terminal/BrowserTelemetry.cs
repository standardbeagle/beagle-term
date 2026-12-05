using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeagleTerm.Terminal;

/// <summary>
/// What a browser panel's telemetry may carry, and the one place that decides it
/// (docs/features/browser-watch.md). The page reports console output, uncaught errors, network
/// requests and navigations; before any of it leaves the window's machine (the GUI backend's relay) and
/// again before the daemon hands it to a watcher, each event is rebuilt here from an allowlist of fields
/// per type. A field this does not name — a cookie, a form value, anything a page or a future bridge
/// adds — is never copied.
///
/// <para>
/// <b>Without <c>bodies</c></b> no request or response headers and no bodies cross at all. <b>With it</b>
/// headers and bodies are kept, bounded, but every header whose name says it is a credential
/// (<c>Authorization</c>, <c>Cookie</c>, <c>Set-Cookie</c>, <c>X-Api-Key</c>, anything naming a token,
/// secret, session, auth …) has its value replaced, and a JSON or form body has the values of the same
/// keys replaced. Always, bodies or not: a URL loses its user:password and the values of query and
/// fragment parameters that carry credentials (an OAuth <c>code</c>, <c>access_token</c>, <c>id_token</c>
/// …), and free text (console, errors, bodies) loses anything shaped like a bearer token or a JWT.
/// </para>
///
/// <para>Idempotent: sanitizing a sanitized event changes nothing, so both hops may apply it.</para>
/// </summary>
public static class BrowserTelemetry
{
    public const string Redacted = "[redacted]";
    public const int MaxUrlChars = 2048;
    public const int MaxTextChars = 4000;
    public const int MaxStackChars = 8000;
    public const int MaxTitleChars = 500;
    public const int MaxBodyChars = 8192;
    public const int MaxHeaders = 64;
    public const int MaxHeaderValueChars = 1024;
    public const int MaxIdChars = 64;

    /// <summary>The event types a page reports, and the end of the stream.</summary>
    public static readonly IReadOnlySet<string> EventTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "console", "error", "request", "response", "nav", "load", "closed",
    };

    /// <summary>
    /// The groups a watcher selects with <c>types</c>, and the event types each admits. <c>console</c>
    /// includes uncaught errors, as the <c>console</c> verb does; <c>errors</c> is the errors alone.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> Groups = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["console"] = ["console", "error"],
        ["errors"] = ["error"],
        ["network"] = ["request", "response"],
        ["nav"] = ["nav", "load"],
    };

    /// <summary>True when a watcher that chose <paramref name="groups"/> gets events of <paramref name="type"/>.</summary>
    public static bool Wants(IReadOnlySet<string> groups, string type)
    {
        foreach (var g in groups)
            if (Groups.TryGetValue(g, out var types) && Array.IndexOf(types, type) >= 0) return true;
        return false;
    }

    private static readonly HashSet<string> Levels = new(StringComparer.Ordinal) { "log", "info", "warn", "error", "debug" };
    private static readonly HashSet<string> NavKinds = new(StringComparer.Ordinal) { "load", "push", "replace", "pop", "hash", "leave" };
    private static readonly HashSet<string> LoadStates = new(StringComparer.Ordinal) { "loading", "interactive", "complete" };
    private static readonly HashSet<string> ErrorKinds = new(StringComparer.Ordinal) { "error", "unhandledrejection" };
    private static readonly HashSet<string> CloseReasons = new(StringComparer.Ordinal) { "panel-closed", "desktop-closed" };

    /// <summary>
    /// The event as it may cross, or null when it is not one (unknown type, not an object). Only the
    /// fields named here are copied, each bounded; headers and bodies only when <paramref name="bodies"/>.
    /// </summary>
    public static JsonObject? Sanitize(JsonElement ev, bool bodies)
    {
        if (ev.ValueKind != JsonValueKind.Object || Str(ev, "type") is not { } type || !EventTypes.Contains(type)) return null;
        var o = new JsonObject { ["type"] = type };
        if (Num(ev, "at") is { } at && at > 0) o["at"] = (long)at;
        switch (type)
        {
            case "console":
                o["level"] = Str(ev, "level") is { } l && Levels.Contains(l) ? l : "log";
                o["text"] = Text(Str(ev, "text") ?? "", MaxTextChars);
                Source(ev, o);
                if (Num(ev, "repeat") is { } rep && rep > 1) o["repeat"] = (long)Math.Min(rep, int.MaxValue);
                break;
            case "error":
                o["kind"] = Str(ev, "kind") is { } k && ErrorKinds.Contains(k) ? k : "error";
                o["message"] = Text(Str(ev, "message") ?? "", MaxTextChars);
                Source(ev, o);
                if (Str(ev, "stack") is { Length: > 0 } stack) o["stack"] = Text(stack, MaxStackChars);
                break;
            case "request":
            case "response":
                if (Id(Str(ev, "id")) is { } id) o["id"] = id;
                o["method"] = Method(Str(ev, "method"));
                o["url"] = RedactUrl(Str(ev, "url") ?? "");
                if (Word(Str(ev, "initiator")) is { } ini) o["initiator"] = ini;
                if (type == "response")
                {
                    if (Num(ev, "status") is { } st && st >= 0 && st < 1000) o["status"] = (int)st;
                    if (Num(ev, "durationMs") is { } ms && ms >= 0) o["durationMs"] = Math.Round(ms, 1);
                    if (Num(ev, "size") is { } size && size >= 0) o["size"] = (long)size;
                    if (Mime(Str(ev, "mimeType")) is { } mime) o["mimeType"] = mime;
                    if (Str(ev, "error") is { Length: > 0 } err) o["error"] = Text(err, 500);
                }
                if (bodies)
                {
                    if (Headers(ev) is { } h) o["headers"] = h;
                    if (Str(ev, "body") is { } body)
                    {
                        var (clean, cut) = Body(body, Str(ev, "mimeType"));
                        o["body"] = clean;
                        if (cut || ev.TryGetProperty("bodyTruncated", out var bt) && bt.ValueKind == JsonValueKind.True)
                            o["bodyTruncated"] = true;
                    }
                }
                break;
            case "nav":
                o["kind"] = Str(ev, "kind") is { } nk && NavKinds.Contains(nk) ? nk : "load";
                o["url"] = RedactUrl(Str(ev, "url") ?? "");
                if (Str(ev, "title") is { } title) o["title"] = Text(title, MaxTitleChars);
                break;
            case "load":
                o["state"] = Str(ev, "state") is { } ls && LoadStates.Contains(ls) ? ls : "loading";
                o["url"] = RedactUrl(Str(ev, "url") ?? "");
                if (Str(ev, "title") is { } lt) o["title"] = Text(lt, MaxTitleChars);
                if (Num(ev, "status") is { } ls2 && ls2 > 0 && ls2 < 1000) o["status"] = (int)ls2;
                break;
            case "closed":
                o["reason"] = Str(ev, "reason") is { } r && CloseReasons.Contains(r) ? r : "panel-closed";
                break;
        }
        return o;
    }

    // -- URLs -------------------------------------------------------------------------------------

    private static readonly Regex UserInfo = new(@"^([a-zA-Z][a-zA-Z0-9+.\-]*://)[^/?#@]*@", RegexOptions.Compiled);

    /// <summary>
    /// The URL with its user:password removed and the values of credential-bearing query and fragment
    /// parameters replaced, bounded. A <c>data:</c> URL keeps only its media type.
    /// </summary>
    public static string RedactUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            return (comma > 0 ? url[..Math.Min(comma, 100)] : "data:") + ",…";
        }
        if (url.Length > MaxUrlChars * 4) url = url[..(MaxUrlChars * 4)];
        url = UserInfo.Replace(url, "$1");
        string fragment = "";
        var hash = url.IndexOf('#');
        if (hash >= 0) { fragment = url[(hash + 1)..]; url = url[..hash]; }
        string query = "";
        var q = url.IndexOf('?');
        if (q >= 0) { query = url[(q + 1)..]; url = url[..q]; }
        var sb = new StringBuilder(url);
        if (q >= 0) sb.Append('?').Append(RedactParams(query));
        if (hash >= 0) sb.Append('#').Append(fragment.Contains('=') ? RedactParams(fragment) : fragment);
        var s = sb.ToString();
        return s.Length > MaxUrlChars ? s[..MaxUrlChars] + "…" : s;
    }

    /// <summary><c>a=1&amp;token=x</c> with the values of credential names replaced; order and names kept.</summary>
    public static string RedactParams(string query)
    {
        if (query.Length == 0) return query;
        var parts = query.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;
            var name = parts[i][..eq];
            string decoded;
            try { decoded = Uri.UnescapeDataString(name.Replace('+', ' ')); }
            catch (Exception) { decoded = name; }
            if (IsSecretName(decoded)) parts[i] = name + "=" + Redacted;
        }
        return string.Join('&', parts);
    }

    private static readonly string[] SecretFragments =
    [
        "token", "secret", "password", "passwd", "session", "signature", "apikey", "credential", "cookie",
        "csrf", "xsrf", "privatekey", "accesskey", "clientassertion",
    ];

    private static readonly HashSet<string> SecretExact = new(StringComparer.Ordinal)
    {
        "code", "key", "sig", "pwd", "pass", "otp", "ticket", "assertion", "samlresponse", "samlrequest", "auth",
        "authorization", "oauthverifier", "jwt", "pin", "sid",
    };

    /// <summary>
    /// True when a parameter, JSON key or header named <paramref name="name"/> carries a credential.
    /// Case, '-' and '_' are ignored (<c>X-Api-Key</c>, <c>api_key</c>, <c>apiKey</c> are one name).
    /// </summary>
    public static bool IsSecretName(string name)
    {
        var n = Normalize(name);
        if (n.Length == 0) return false;
        if (SecretExact.Contains(n)) return true;
        foreach (var f in SecretFragments)
            if (n.Contains(f, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>A header's name is a credential by the parameter rule, or by naming auth at all (<c>Proxy-Authorization</c>, <c>X-Auth-User</c>).</summary>
    public static bool IsSecretHeader(string name)
    {
        var n = Normalize(name);
        return IsSecretName(name) || n.Contains("auth", StringComparison.Ordinal) || n is "setcookie" or "cookie";
    }

    private static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            if (c is not ('-' or '_' or ' ' or '.')) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    // -- Free text --------------------------------------------------------------------------------

    // A credential, not prose: the value must hold a digit or token punctuation ("Bearer instruments" is left alone).
    private static readonly Regex Bearer = new(@"(?i)\b(bearer)(\s+)(?=[A-Za-z0-9\-._~+/]*[0-9._\-~+/])[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.Compiled);
    private static readonly Regex Basic = new(@"(?i)\b(basic)(\s+)(?=[A-Za-z0-9+/]*[0-9+/])[A-Za-z0-9+/]{8,}={0,2}", RegexOptions.Compiled);
    private static readonly Regex Jwt = new(@"\beyJ[A-Za-z0-9_\-]{6,}\.[A-Za-z0-9_\-]{6,}\.[A-Za-z0-9_\-]{6,}", RegexOptions.Compiled);

    /// <summary>Free text bounded, with bearer/basic credentials and JWTs replaced.</summary>
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = Bearer.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + Redacted);
        text = Basic.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + Redacted);
        return Jwt.Replace(text, Redacted);
    }

    private static string Text(string text, int max)
    {
        if (text.Length > max * 2) text = text[..(max * 2)];
        text = RedactText(text);
        return text.Length > max ? text[..max] + "…" : text;
    }

    // -- Headers and bodies -----------------------------------------------------------------------

    private static JsonObject? Headers(JsonElement ev)
    {
        if (!ev.TryGetProperty("headers", out var h)) return null;
        var o = new JsonObject();
        void Add(string? name, string? value)
        {
            if (string.IsNullOrWhiteSpace(name) || value is null || o.Count >= MaxHeaders) return;
            var key = name.Trim().ToLowerInvariant();
            if (key.Length > 128 || o.ContainsKey(key)) return;
            o[key] = IsSecretHeader(key) ? Redacted
                : Text(value, MaxHeaderValueChars);
        }
        if (h.ValueKind == JsonValueKind.Object)
            foreach (var p in h.EnumerateObject()) Add(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText());
        else if (h.ValueKind == JsonValueKind.Array)
            foreach (var pair in h.EnumerateArray())
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2
                    && pair[0].ValueKind == JsonValueKind.String && pair[1].ValueKind == JsonValueKind.String)
                    Add(pair[0].GetString(), pair[1].GetString());
        return o.Count == 0 ? null : o;
    }

    /// <summary>A body bounded, with the values of credential keys replaced in JSON and form bodies.</summary>
    public static (string Body, bool Truncated) Body(string body, string? mimeType)
    {
        var cut = false;
        if (body.Length > MaxBodyChars) { body = body[..MaxBodyChars]; cut = true; }
        var trimmed = body.TrimStart();
        if (!cut && trimmed.Length > 0 && trimmed[0] is '{' or '[')
        {
            try
            {
                var node = JsonNode.Parse(body);
                if (node is not null)
                {
                    RedactJson(node);
                    return (node.ToJsonString(), false);
                }
            }
            catch (JsonException) { /* not JSON after all: treat as text */ }
        }
        var form = mimeType?.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true
                   || (trimmed.Length > 0 && !trimmed.Contains(' ') && !trimmed.Contains('\n') && trimmed.Contains('=')
                       && trimmed[0] is not ('{' or '['));
        if (form) body = RedactParams(body);
        else if (cut && trimmed.Length > 0 && trimmed[0] is '{' or '[') body = RedactJsonText(body);
        return (RedactText(body), cut);
    }

    private static void RedactJson(JsonNode node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (IsSecretName(key)) o[key] = Redacted;
                    else if (o[key] is { } child) RedactJson(child);
                }
                break;
            case JsonArray a:
                foreach (var child in a)
                    if (child is not null) RedactJson(child);
                break;
        }
    }

    private static readonly Regex JsonPair = new("\"([^\"\\\\]{1,128})\"\\s*:\\s*(\"(?:[^\"\\\\]|\\\\.)*\"?|[^,}\\]\\s]+)", RegexOptions.Compiled);

    /// <summary>A JSON body cut at the cap no longer parses: its <c>"key": value</c> pairs are redacted by pattern.</summary>
    private static string RedactJsonText(string body) =>
        JsonPair.Replace(body, m => IsSecretName(m.Groups[1].Value) ? $"\"{m.Groups[1].Value}\":\"{Redacted}\"" : m.Value);

    // -- Small fields ----------------------------------------------------------------------------

    private static void Source(JsonElement ev, JsonObject o)
    {
        if (!ev.TryGetProperty("source", out var s) || s.ValueKind != JsonValueKind.Object) return;
        var src = new JsonObject();
        if (Str(s, "url") is { Length: > 0 } u) src["url"] = RedactUrl(u);
        if (Num(s, "line") is { } line && line >= 0) src["line"] = (long)line;
        if (Num(s, "col") is { } col && col >= 0) src["col"] = (long)col;
        if (src.Count > 0) o["source"] = src;
    }

    private static string Method(string? m)
    {
        if (string.IsNullOrEmpty(m) || m.Length > 16 || !m.All(char.IsAsciiLetter)) return "GET";
        return m.ToUpperInvariant();
    }

    private static string? Word(string? w) =>
        w is { Length: > 0 and <= 32 } && w.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? w : null;

    private static string? Id(string? id) =>
        id is { Length: > 0 and <= MaxIdChars } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':') ? id : null;

    private static string? Mime(string? m)
    {
        if (string.IsNullOrWhiteSpace(m)) return null;
        var semi = m.IndexOf(';');
        var t = (semi >= 0 ? m[..semi] : m).Trim().ToLowerInvariant();
        return t.Length is > 0 and <= 100 && t.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '+' or '.') ? t : null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            && !double.IsNaN(d) && !double.IsInfinity(d) ? d : null;
}
