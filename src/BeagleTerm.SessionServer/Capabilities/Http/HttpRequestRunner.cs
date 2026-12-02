using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Api;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>One finished exchange: what the panel shows, and the exit code a prompt command reports.</summary>
internal sealed record HttpExchangeResult(HttpRequestSpec Request, HttpResponseView Response, int ExitCode);

/// <summary>
/// Sends <see cref="HttpRequestSpec"/>s from THIS host through <see cref="ApiService"/> (which keeps its
/// redirect, credential-origin and body-size rules) and keeps the host's bounded history. One per
/// daemon, shared by the prompt (<c>curl …</c> in <c>sm.exec</c>) and the panel (<c>http.send</c>),
/// so both feed the same history.
///
/// <para>
/// Secrets: references are resolved here, for the send only. The history, the reply and the prompt's
/// object carry the TEMPLATE; a response that echoes a value back (an <c>/anything</c> endpoint) is
/// redacted before it leaves, both by the values this send resolved and by every value the host holds.
/// </para>
/// </summary>
internal sealed partial class HttpRequestRunner : IDisposable
{
    /// <summary>Exchanges kept in history.</summary>
    internal const int MaxHistory = 200;

    /// <summary>A request body longer than this is not kept in history (the entry stays, without its request).</summary>
    internal const int MaxHistoryBodyChars = 64 * 1024;

    /// <summary>
    /// Body text handed to the panel. Below the transcript's line bound (the prompt's object is
    /// recorded there) and far below the 10 MB the client buffers.
    /// </summary>
    internal const int MaxShownBodyChars = 1024 * 1024;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ApiService _api;
    private readonly SecretLookup _secrets;
    private readonly Func<string, string> _redactHeld;
    private readonly TimeProvider _time;
    private readonly Lock _historyLock = new();
    private readonly LinkedList<HttpHistoryEntry> _history = new();
    private int _nextId = 1;

    public HttpRequestRunner(ApiService? api = null, SecretLookup? secrets = null, Func<string, string>? redactHeld = null, TimeProvider? time = null)
    {
        _api = api ?? new ApiService();
        _secrets = secrets ?? (name =>
        {
            var (found, _) = Secrets.SecretLeaseCache.Process.Resolve([name]);
            return found.Count > 0 ? found[0].Value : null;
        });
        _redactHeld = redactHeld ?? Secrets.SecretText.Redact;
        _time = time ?? TimeProvider.System;
    }

    public void Dispose() => _api.Dispose();

    [GeneratedRegex(@"^[A-Za-z0-9!#$%&'*+.^_`|~\-]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex MethodToken();

    public async Task<HttpExchangeResult> SendAsync(HttpRequestSpec request, HttpEnvironment? environment, CancellationToken ct)
    {
        var resolved = HttpVariables.Resolve(request, environment, n => _secrets(n));
        if (resolved.Missing.Count > 0)
        {
            // Names only: a missing secret is named, never guessed at or echoed.
            return Finish(request, Failure(request, "Unresolved: " + string.Join(", ", resolved.Missing)), 1, 0);
        }

        var spec = resolved.Request;
        if (!MethodToken().IsMatch(spec.Method))
            return Finish(request, Failure(request, "Invalid method"), 1, 0);
        var apiRequest = ToApiRequest(spec, out var invalid);
        if (apiRequest is null)
            return Finish(request, Failure(request, invalid ?? "Invalid URL"), 1, 0);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (spec.TimeoutSeconds is { } seconds) timeoutCts.CancelAfter(TimeSpan.FromSeconds(seconds));

        var started = _time.GetTimestamp();
        ApiResponse response;
        try
        {
            response = await _api.SendAsync(apiRequest, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Finish(request, Failure(request, "Request timed out") with { ElapsedMs = Elapsed(started) }, 28, 0);
        }

        string Redact(string text)
        {
            foreach (var value in resolved.SecretValues)
                if (value.Length > 0) text = text.Replace(value, "[secret]", StringComparison.Ordinal);
            return _redactHeld(text);
        }

        if (response.StatusCode == 0)
        {
            var (error, code) = Classify(response.StatusDescription);
            return Finish(request, Failure(request, error) with { ElapsedMs = response.Timing?.Total.TotalMilliseconds ?? Elapsed(started) }, code, 0);
        }

        var raw = response.RawBody ?? "";
        var size = response.ContentLength ?? Encoding.UTF8.GetByteCount(raw);
        var truncated = raw.Length > MaxShownBodyChars;
        var view = new HttpResponseView
        {
            Status = response.StatusCode,
            StatusText = response.StatusDescription is null ? null : Redact(response.StatusDescription),
            ElapsedMs = response.Timing?.Total.TotalMilliseconds ?? Elapsed(started),
            SizeBytes = size,
            ContentType = response.ContentType,
            Headers = response.Headers.Select(h => new HttpKeyValue { Name = h.Key, Value = Redact(h.Value) }).ToList(),
            Body = Redact(truncated ? raw[..MaxShownBodyChars] : raw),
            BodyTruncated = truncated,
            Insecure = spec.Insecure,
            CredentialsWithheld = response.CredentialsWithheld,
        };
        var exit = spec.FailOnError && view.Status >= 400 ? 22 : 0;
        return Finish(request, view, exit, size);
    }

    private double Elapsed(long started) => _time.GetElapsedTime(started).TotalMilliseconds;

    private static HttpResponseView Failure(HttpRequestSpec request, string error) =>
        new() { Status = 0, Error = error, Insecure = request.Insecure };

    /// <summary>
    /// An allowlisted reason for a transport failure and curl's exit code for it. The exception's own
    /// text never reaches a client (security rule 3).
    /// </summary>
    internal static (string Error, int ExitCode) Classify(string? detail)
    {
        var d = detail ?? "";
        bool Has(string s) => d.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("Invalid URI")) return ("Invalid URL", 3);
        if (Has("timed out") || Has("Timeout")) return ("Request timed out", 28);
        if (Has("No such host") || Has("Name or service not known") || Has("nodename nor servname") || Has("Name does not resolve") || Has("resolve"))
            return ("Could not resolve host", 6);
        if (Has("refused")) return ("Connection refused", 7);
        if (Has("SSL") || Has("certificate") || Has("TLS")) return ("TLS handshake or certificate failed (curl -k skips verification)", 60);
        if (Has("byte limit") || Has("exceeds the")) return ("Response body exceeds the 10 MB limit", 63);
        if (Has("reset") || Has("forcibly closed") || Has("prematurely")) return ("Connection closed by the server", 56);
        return ("Request failed", 1);
    }

    private HttpExchangeResult Finish(HttpRequestSpec template, HttpResponseView view, int exitCode, long size)
    {
        var bodyLength = template.Body?.Text?.Length ?? 0;
        var entry = new HttpHistoryEntry
        {
            At = _time.GetUtcNow(),
            Method = template.Method,
            Url = RedactUrlForDisplay(template),
            Status = view.Status,
            ElapsedMs = view.ElapsedMs,
            SizeBytes = size,
            Error = view.Error,
            Request = bodyLength > MaxHistoryBodyChars ? null : template,
        };
        lock (_historyLock)
        {
            entry = entry with { Id = _nextId++ };
            _history.AddLast(entry);
            while (_history.Count > MaxHistory) _history.RemoveFirst();
        }
        return new HttpExchangeResult(template, view, exitCode);
    }

    private static string RedactUrlForDisplay(HttpRequestSpec r) =>
        r.Url + (r.Query.Count(q => q.Enabled) == 0 ? "" : "?" + string.Join('&',
            r.Query.Where(q => q.Enabled).Select(q => q.Value.Length == 0 ? q.Name : q.Name + "=" + q.Value)));

    /// <summary>Newest first, without requests. <paramref name="limit"/> is clamped to the history's size.</summary>
    public IReadOnlyList<HttpHistoryEntry> History(int limit)
    {
        lock (_historyLock)
            return _history.Reverse().Take(Math.Clamp(limit, 1, MaxHistory)).Select(e => e with { Request = null }).ToList();
    }

    /// <summary>One entry with its request; credentials redacted unless asked for.</summary>
    public HttpHistoryEntry? HistoryEntry(int id, bool includeCredentials)
    {
        HttpHistoryEntry? found;
        lock (_historyLock) found = _history.FirstOrDefault(e => e.Id == id);
        if (found?.Request is null || includeCredentials) return found;
        return found with { Request = RedactCredentials(found.Request) };
    }

    /// <summary>The request with every credential value replaced (secret references kept).</summary>
    public static HttpRequestSpec RedactCredentials(HttpRequestSpec r)
    {
        var auth = r.Auth ?? new HttpAuthSpec();
        return r with
        {
            Headers = r.Headers.Select(h => CurlFormatter.IsSensitiveHeader(h.Name, auth) ? h with { Value = CurlFormatter.RedactValue(h.Value) } : h).ToList(),
            Auth = auth with
            {
                Token = auth.Token is null ? null : CurlFormatter.RedactValue(auth.Token),
                Password = auth.Password is null ? null : CurlFormatter.RedactValue(auth.Password),
                KeyValue = auth.KeyValue is null ? null : CurlFormatter.RedactValue(auth.KeyValue),
            },
        };
    }

    // ---- spec -> ApiRequest -----------------------------------------------------------------

    internal static string EncodeForm(IEnumerable<HttpKeyValue> fields) =>
        string.Join('&', fields.Where(f => f.Enabled).Select(f => Uri.EscapeDataString(f.Name) + "=" + Uri.EscapeDataString(f.Value)));

    /// <summary>The wire request for a RESOLVED spec, or null with why.</summary>
    internal static ApiRequest? ToApiRequest(HttpRequestSpec spec, out string? invalid)
    {
        invalid = null;
        var url = spec.Url.Trim();
        // curl's own default for a URL without a scheme.
        if (!url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        var query = spec.Query.Where(q => q.Enabled).Select(q => q.Value.Length == 0 ? q.Name : q.Name + "=" + q.Value).ToList();
        var auth = spec.Auth ?? new HttpAuthSpec();
        if (auth.Type == HttpAuthTypes.ApiKey && auth.KeyIn == "query" && !string.IsNullOrEmpty(auth.KeyName))
            query.Add(Uri.EscapeDataString(auth.KeyName) + "=" + Uri.EscapeDataString(auth.KeyValue ?? ""));
        if (query.Count > 0) url += (url.Contains('?') ? "&" : "?") + string.Join('&', query);

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            invalid = "Invalid URL (http and https only)";
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? contentTypeHeader = null;
        foreach (var h in spec.Headers.Where(h => h.Enabled && h.Name.Length > 0))
        {
            if (h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { contentTypeHeader = h.Value; continue; }
            headers[h.Name] = headers.TryGetValue(h.Name, out var existing)
                ? existing + (h.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ") + h.Value
                : h.Value;
        }

        switch (auth.Type)
        {
            case HttpAuthTypes.Basic:
                headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes((auth.Username ?? "") + ":" + (auth.Password ?? "")));
                break;
            case HttpAuthTypes.Bearer:
                headers["Authorization"] = "Bearer " + (auth.Token ?? "");
                break;
            case HttpAuthTypes.ApiKey when auth.KeyIn != "query" && !string.IsNullOrEmpty(auth.KeyName):
                headers[auth.KeyName] = auth.KeyValue ?? "";
                break;
        }

        string? body = null;
        string? contentType = null;
        var b = spec.Body ?? new HttpBodySpec();
        switch (b.Mode)
        {
            case HttpBodyModes.Raw:
                body = b.Text ?? "";
                contentType = contentTypeHeader ?? b.ContentType ?? HttpCommandLine.DefaultRawContentType;
                break;
            case HttpBodyModes.Json:
                body = b.Text ?? "";
                contentType = contentTypeHeader ?? "application/json";
                headers.TryAdd("Accept", "application/json");
                break;
            case HttpBodyModes.Form:
                body = EncodeForm(b.Fields);
                contentType = contentTypeHeader ?? HttpCommandLine.DefaultRawContentType;
                break;
            case HttpBodyModes.Multipart:
            {
                var boundary = "------------------------" + Guid.NewGuid().ToString("N")[..24];
                var sb = new StringBuilder();
                foreach (var f in b.Fields.Where(f => f.Enabled))
                {
                    sb.Append("--").Append(boundary).Append("\r\n")
                      .Append("Content-Disposition: form-data; name=\"").Append(f.Name.Replace("\"", "%22")).Append("\"\r\n\r\n")
                      .Append(f.Value).Append("\r\n");
                }
                sb.Append("--").Append(boundary).Append("--\r\n");
                body = sb.ToString();
                contentType = "multipart/form-data; boundary=" + boundary;
                break;
            }
        }

        return new ApiRequest
        {
            Method = spec.Method,
            Uri = uri.AbsoluteUri,
            Headers = headers,
            Body = body,
            ContentType = contentType,
            Insecure = spec.Insecure,
            FollowRedirects = spec.FollowRedirects,
        };
    }

    // ---- the prompt's object ----------------------------------------------------------------

    /// <summary>Widget kind of the prompt's object, and of the panel kind it pops out into.</summary>
    internal const string WidgetKind = "httpRequest";

    /// <summary>
    /// The object a typed curl/wget reports: the request (template) and its response, as plain
    /// dictionaries so the output path's secret redaction walks every string in it.
    /// </summary>
    /// <summary>
    /// The largest body the prompt's object carries. The object is also a console-history entry,
    /// and an entry over <c>ConsoleHistoryBudget.MaxEntryChars</c> (1M) is kept as a generic row
    /// WITHOUT its widget — the panel would come back blank. Sending again from the panel shows the
    /// full (display-capped) body.
    /// </summary>
    internal const int MaxPromptBodyChars = 256 * 1024;

    public static ObjectData ToObject(HttpExchangeResult result, string source)
    {
        var r = result.Response;
        if (r.Body is { Length: > MaxPromptBodyChars } big)
            r = r with { Body = big[..MaxPromptBodyChars], BodyTruncated = true };
        var status = r.Status == 0 ? (r.Error ?? "failed") : r.Status.ToString(CultureInfo.InvariantCulture);
        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = "BeagleHttpExchange",
            DisplayName = $"{result.Request.Method} {result.Request.Url} -> {status}",
            Kind = ObjectKind.ApiResponse,
            Widget = WidgetKind,
            Properties = new Dictionary<string, object?>
            {
                ["source"] = source,
                ["request"] = ToPlain(JsonSerializer.SerializeToElement(result.Request, Json)),
                ["response"] = ToPlain(JsonSerializer.SerializeToElement(r, Json)),
            },
        };
    }

    internal static object? ToPlain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => ToPlain(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(ToPlain).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
