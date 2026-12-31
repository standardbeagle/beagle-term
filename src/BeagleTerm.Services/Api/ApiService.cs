using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.PowerShell.Api;

/// <summary>
/// Wraps HttpClient to provide session-based REST API calls with timing and history.
/// All methods return error responses on failure rather than throwing.
/// </summary>
public sealed class ApiService : IDisposable
{
    private const int MaxHistoryEntries = 500;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>Maximum bytes of response body buffered per request.</summary>
    internal long MaxBodyBytes { get; init; } = 10L * 1024 * 1024;

    /// <summary>Deadline for reading a response body once headers have arrived.</summary>
    internal TimeSpan BodyReadTimeout { get; init; } = TimeSpan.FromSeconds(100);

    /// <summary>Approximate cap on text retained across all history entries.</summary>
    internal long MaxHistoryBytes { get; init; } = 32L * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly Func<HttpMessageHandler>? _insecureHandlerFactory;
    private readonly Lock _insecureLock = new();
    private HttpClient? _insecureClient;
    private readonly ConcurrentDictionary<string, ApiSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ApiHistoryEntry> _history = new();
    private readonly Lock _historyLock = new();
    private string? _activeSessionName;
    private int _nextHistoryId;
    private long _historyBytes;

    /// <summary>Redirects followed for one request before the 3xx itself is returned.</summary>
    internal const int MaxRedirects = 10;

    // Redirects are followed HERE, one hop at a time (see SendAsync). The handler's own
    // auto-redirect re-sends every header but Authorization to wherever Location points, which
    // carried a header API key and the session's default headers to another origin.
    public ApiService() : this(NewHandler(insecure: false), () => NewHandler(insecure: true)) { }

    internal ApiService(HttpMessageHandler handler) : this(handler, null) { }

    /// <param name="insecureHandlerFactory">
    /// The handler for a request that asked to skip certificate verification, built on first use.
    /// Null (tests) sends those through <paramref name="handler"/> too.
    /// </param>
    internal ApiService(HttpMessageHandler handler, Func<HttpMessageHandler>? insecureHandlerFactory)
    {
        _httpClient = new HttpClient(handler);
        _insecureHandlerFactory = insecureHandlerFactory;
    }

    // One handler serves every caller, so it keeps no cookies: those a redirect sets live in the
    // jar of the one SendAsync call that follows it.
    private static HttpClientHandler NewHandler(bool insecure)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (insecure)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return handler;
    }

    private HttpClient ClientFor(ApiRequest request)
    {
        if (!request.Insecure || _insecureHandlerFactory is null) return _httpClient;
        lock (_insecureLock)
            return _insecureClient ??= new HttpClient(_insecureHandlerFactory());
    }

    /// <summary>
    /// Creates and stores a named API session.
    /// </summary>
    public ApiSession CreateSession(
        string name,
        string baseUrl,
        ApiAuthConfig? auth = null,
        Dictionary<string, string>? defaultHeaders = null)
    {
        var session = new ApiSession
        {
            Name = name,
            BaseUrl = baseUrl.TrimEnd('/'),
            Auth = auth,
            DefaultHeaders = defaultHeaders ?? new(),
            Created = DateTime.UtcNow,
        };

        _sessions[name] = session;
        return session;
    }

    /// <summary>
    /// Retrieves a session by name, or null if not found.
    /// </summary>
    public ApiSession? GetSession(string name)
    {
        return _sessions.TryGetValue(name, out var session) ? session : null;
    }

    /// <summary>
    /// Returns all stored sessions.
    /// </summary>
    public List<ApiSession> GetAllSessions()
    {
        return _sessions.Values.ToList();
    }

    /// <summary>
    /// Removes a session by name. Returns true if found and removed.
    /// </summary>
    public bool RemoveSession(string name)
    {
        var removed = _sessions.TryRemove(name, out _);
        if (removed && string.Equals(_activeSessionName, name, StringComparison.OrdinalIgnoreCase))
            _activeSessionName = null;
        return removed;
    }

    /// <summary>
    /// Sets the active (default) session by name. Returns false if the session does not exist.
    /// </summary>
    public bool SetActiveSession(string name)
    {
        if (!_sessions.ContainsKey(name))
            return false;
        _activeSessionName = name;
        return true;
    }

    /// <summary>
    /// Returns the currently active session, or null if none is set.
    /// </summary>
    public ApiSession? GetActiveSession()
    {
        if (_activeSessionName is null)
            return null;
        return _sessions.TryGetValue(_activeSessionName, out var session) ? session : null;
    }

    /// <summary>
    /// Sends an HTTP request with timing capture, auth, and header merging.
    /// Returns an error ApiResponse on failure rather than throwing.
    /// </summary>
    public async Task<ApiResponse> SendAsync(ApiRequest request, CancellationToken ct = default)
    {
        var totalStopwatch = Stopwatch.StartNew();

        // Resolve session
        var sessionName = request.SessionName ?? _activeSessionName;
        ApiSession? session = null;
        if (sessionName is not null)
            _sessions.TryGetValue(sessionName, out session);

        // Build the full URI
        var uri = ResolveUri(request.Uri, session);
        if (uri is null)
        {
            return CreateErrorResponse(request, 0, "Invalid URI: cannot resolve request URI");
        }

        var method = new HttpMethod(request.Method);
        var requestBody = request.Body;
        var initialUri = uri;
        var credentialsWithheld = false;
        var client = ClientFor(request);
        var redirectCookies = new CookieContainer();

        // Send and capture timing
        try
        {
            var sendStopwatch = Stopwatch.StartNew();
            HttpResponseMessage httpResponse;
            for (var hop = 0; ; hop++)
            {
                // The session's credentials are scoped to the session's origin. ResolveUri takes
                // an absolute request URI as-is, so without this every absolute URL — whatever
                // host it names — was sent the active session's bearer token, basic password or
                // API key, and its default headers (which is where hand-rolled auth lives). Same
                // origin, or the request says so explicitly. Decided again for EVERY hop: a
                // redirect is the server choosing the next URL, and the first URL passing the
                // check says nothing about the one it points to.
                var hopSession = session is not null
                    && (request.AllowCrossOriginCredentials || IsSessionOrigin(uri, session))
                    ? session : null;
                if (session is not null && hopSession is null
                    && (session.Auth is { Strategy: not ApiAuthStrategy.None } || session.DefaultHeaders.Count > 0))
                    credentialsWithheld = true;

                // The request's own headers were written for the URL the caller named. On a hop to
                // another origin only content negotiation follows; anything else may be a credential.
                var negotiationOnly = !request.AllowCrossOriginCredentials && !IsSameOrigin(uri, initialUri);

                using var httpRequest = BuildHttpRequest(request, method, uri, hopSession, requestBody, negotiationOnly,
                    redirectCookies.GetCookieHeader(uri), out var requestHeadersWithheld);
                credentialsWithheld |= requestHeadersWithheld;

                httpResponse = await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                var next = request.FollowRedirects && hop < MaxRedirects ? RedirectTarget(httpResponse, uri) : null;
                if (next is null) break;

                // 303 turns everything but HEAD into a GET; 301/302 do that to POST only (what
                // every client does, whatever the RFC first said); 307/308 repeat the request.
                var status = (int)httpResponse.StatusCode;
                if ((status == 303 && method != HttpMethod.Head)
                    || (status is 300 or 301 or 302 && method == HttpMethod.Post))
                {
                    method = HttpMethod.Get;
                    requestBody = null;
                }
                KeepCookies(redirectCookies, uri, httpResponse);
                httpResponse.Dispose();
                uri = next;
            }
            using var responseLifetime = httpResponse;
            var serverProcessingTime = sendStopwatch.Elapsed;

            var downloadStopwatch = Stopwatch.StartNew();
            string rawBody;
            using (var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                bodyCts.CancelAfter(BodyReadTimeout);
                try
                {
                    rawBody = await ReadBodyCappedAsync(httpResponse.Content, MaxBodyBytes, bodyCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Response body not completed within {BodyReadTimeout.TotalSeconds:0.#}s");
                }
            }
            var contentDownloadTime = downloadStopwatch.Elapsed;

            totalStopwatch.Stop();

            var responseContentType = httpResponse.Content.Headers.ContentType?.MediaType;
            var contentLength = httpResponse.Content.Headers.ContentLength;

            // Collect response headers
            var responseHeaders = new Dictionary<string, string>();
            foreach (var header in httpResponse.Headers)
                responseHeaders[header.Key] = string.Join(", ", header.Value);
            foreach (var header in httpResponse.Content.Headers)
                responseHeaders[header.Key] = string.Join(", ", header.Value);

            // Auto-deserialize JSON body
            object? body = rawBody;
            if (responseContentType is not null &&
                responseContentType.Contains("json", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(rawBody))
            {
                try
                {
                    body = JsonSerializer.Deserialize<JsonElement>(rawBody, JsonOptions);
                }
                catch (JsonException)
                {
                    // Keep raw string as body
                }
            }

            var timing = new ApiTimingInfo
            {
                ServerProcessing = serverProcessingTime,
                ContentDownload = contentDownloadTime,
                Total = totalStopwatch.Elapsed,
            };

            var response = new ApiResponse
            {
                StatusCode = (int)httpResponse.StatusCode,
                StatusDescription = httpResponse.ReasonPhrase,
                Headers = responseHeaders,
                Body = body,
                RawBody = rawBody,
                ContentType = responseContentType,
                ContentLength = contentLength,
                Timing = timing,
                Request = request,
                CredentialsWithheld = credentialsWithheld,
            };

            AddToHistory(request, response);
            return response;
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Let cancellation propagate
        }
        catch (Exception ex)
        {
            totalStopwatch.Stop();
            var errorResponse = CreateErrorResponse(request, 0, ex.Message);
            AddToHistory(request, errorResponse);
            return errorResponse;
        }
    }

    /// <summary>
    /// Returns recent history entries, optionally limited to the last N.
    /// </summary>
    public List<ApiHistoryEntry> GetHistory(int? limit = null)
    {
        lock (_historyLock)
        {
            if (limit.HasValue && limit.Value > 0)
                return _history.TakeLast(limit.Value).ToList();
            return _history.ToList();
        }
    }

    /// <summary>
    /// Clears all history entries.
    /// </summary>
    public void ClearHistory()
    {
        lock (_historyLock)
        {
            _history.Clear();
            _historyBytes = 0;
            _nextHistoryId = 0;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        lock (_insecureLock) _insecureClient?.Dispose();
    }

    /// <summary>
    /// Reads the response body as a stream, failing as soon as it exceeds <paramref name="maxBytes"/>
    /// rather than buffering an unbounded or endless body.
    /// </summary>
    private static async Task<string> ReadBodyCappedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        var declared = content.Headers.ContentLength;
        if (declared > maxBytes)
            throw new InvalidOperationException(
                $"Response body is {declared} bytes, which exceeds the {maxBytes}-byte limit");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidOperationException(
                    $"Response body exceeded the {maxBytes}-byte limit");
            buffer.Write(chunk, 0, read);
        }

        var encoding = Encoding.UTF8;
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        if (!string.IsNullOrEmpty(charset))
        {
            try { encoding = Encoding.GetEncoding(charset); }
            catch (ArgumentException) { }
        }
        return encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    // Headers that describe the exchange rather than authorize it.
    private static readonly HashSet<string> NegotiationHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Charset", "Accept-Encoding", "Accept-Language", "Content-Type", "User-Agent",
    };

    private static HttpRequestMessage BuildHttpRequest(
        ApiRequest request, HttpMethod method, Uri uri, ApiSession? session, string? body,
        bool negotiationOnly, string redirectCookies, out bool requestHeadersWithheld)
    {
        requestHeadersWithheld = false;

        // Append API key to query string if needed
        if (session?.Auth is { Strategy: ApiAuthStrategy.ApiKey, ApiKeyLocation: ApiKeyLocation.Query } auth
            && auth.ApiKeyName is not null && auth.ApiKeyValue is not null)
        {
            var uriBuilder = new UriBuilder(uri);
            var separator = string.IsNullOrEmpty(uriBuilder.Query) ? "" : "&";
            uriBuilder.Query = uriBuilder.Query.TrimStart('?') + separator +
                Uri.EscapeDataString(auth.ApiKeyName) + "=" +
                Uri.EscapeDataString(auth.ApiKeyValue);
            uri = uriBuilder.Uri;
        }

        var httpRequest = new HttpRequestMessage(method, uri);

        // Merge session default headers with request headers case-insensitively
        // (request wins on conflict) so an override replaces rather than appends.
        var mergedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (session is not null)
        {
            foreach (var (key, value) in session.DefaultHeaders)
                mergedHeaders[key] = value;
        }

        foreach (var (key, value) in request.Headers)
        {
            if (negotiationOnly && !NegotiationHeaders.Contains(key))
            {
                requestHeadersWithheld = true;
                continue;
            }
            mergedHeaders[key] = value;
        }

        foreach (var (key, value) in mergedHeaders)
            httpRequest.Headers.TryAddWithoutValidation(key, value);

        // Apply authentication
        if (session?.Auth is not null)
            ApplyAuth(httpRequest, session.Auth);

        // Beside the caller's own cookies (a header's, or an API key's), never instead of them.
        if (redirectCookies.Length > 0)
        {
            var own = httpRequest.Headers.TryGetValues("Cookie", out var values) ? values.Where(v => v.Length > 0) : [];
            var cookies = string.Join("; ", own.Append(redirectCookies));
            httpRequest.Headers.Remove("Cookie");
            httpRequest.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        // Apply body
        if (body is not null)
        {
            var contentType = request.ContentType ?? "application/json";
            if (contentType.Contains(';'))
            {
                // A media type with parameters (a multipart boundary, an explicit charset): the
                // three-argument constructor accepts a bare media type only and throws on these.
                var content = new StringContent(body, Encoding.UTF8);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
                httpRequest.Content = content;
            }
            else
            {
                httpRequest.Content = new StringContent(body, Encoding.UTF8, contentType);
            }
        }

        return httpRequest;
    }

    /// <summary>
    /// Where a redirect response points, or null when it is not one to follow: not a 3xx with a
    /// Location, not http(s), or a downgrade from https to http.
    /// </summary>
    private static Uri? RedirectTarget(HttpResponseMessage response, Uri current)
    {
        if ((int)response.StatusCode is not (300 or 301 or 302 or 303 or 307 or 308)) return null;
        if (response.Headers.Location is not { } location) return null;

        var target = location.IsAbsoluteUri ? location : new Uri(current, location);
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) return null;
        if (current.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp) return null;
        return target;
    }

    /// <summary>Takes a redirect's cookies into the request's jar, which decides the hosts and paths they go to.</summary>
    private static void KeepCookies(CookieContainer jar, Uri uri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return;
        foreach (var value in values)
        {
            try { jar.SetCookies(uri, value); }
            catch (CookieException) { } // malformed or for another domain: ignored, as a browser does
        }
    }

    private static bool IsSameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    private static Uri? ResolveUri(string requestUri, ApiSession? session)
    {
        // Absolute URI - use as-is. A leading '/' is a path on the session's origin, never an
        // absolute URI: on Unix, Uri.TryCreate("/users", Absolute) succeeds as file:///users, so
        // every session-relative request on a Linux host skipped the base URL and its headers.
        if (!requestUri.StartsWith('/') && Uri.TryCreate(requestUri, UriKind.Absolute, out var absoluteUri))
            return absoluteUri;

        // Relative URI - prepend session base URL
        if (session is null)
            return null;

        var baseUrl = session.BaseUrl;
        var relative = requestUri.TrimStart('/');
        return Uri.TryCreate($"{baseUrl}/{relative}", UriKind.Absolute, out var combined)
            ? combined
            : null;
    }

    /// <summary>
    /// True when <paramref name="uri"/> has the same scheme, host and port as the session's base
    /// URL. A session whose base URL is not an absolute URI has no origin to match.
    /// </summary>
    internal static bool IsSessionOrigin(Uri uri, ApiSession session)
    {
        return Uri.TryCreate(session.BaseUrl, UriKind.Absolute, out var baseUri) && IsSameOrigin(uri, baseUri);
    }

    private static void ApplyAuth(HttpRequestMessage request, ApiAuthConfig auth)
    {
        switch (auth.Strategy)
        {
            case ApiAuthStrategy.Bearer when auth.Token is not null:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
                break;

            case ApiAuthStrategy.Basic when auth.Username is not null && auth.Password is not null:
                var credentials = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{auth.Username}:{auth.Password}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                break;

            case ApiAuthStrategy.ApiKey when auth.ApiKeyName is not null && auth.ApiKeyValue is not null:
                if (auth.ApiKeyLocation == ApiKeyLocation.Header)
                {
                    request.Headers.Remove(auth.ApiKeyName);
                    request.Headers.TryAddWithoutValidation(auth.ApiKeyName, auth.ApiKeyValue);
                }
                // Query location is handled in SendAsync before HttpRequestMessage creation
                break;
        }
    }

    private void AddToHistory(ApiRequest request, ApiResponse response)
    {
        lock (_historyLock)
        {
            var entry = new ApiHistoryEntry
            {
                Id = _nextHistoryId++,
                Timestamp = DateTime.UtcNow,
                Request = request,
                Response = response,
            };

            if (_history.Count >= MaxHistoryEntries)
                RemoveOldestHistory();

            _history.Add(entry);
            _historyBytes += EstimateBytes(entry);

            // Evict oldest until under the byte budget, always keeping the newest entry
            while (_history.Count > 1 && _historyBytes > MaxHistoryBytes)
                RemoveOldestHistory();
        }
    }

    private void RemoveOldestHistory()
    {
        _historyBytes -= EstimateBytes(_history[0]);
        _history.RemoveAt(0);
    }

    // Text is held as UTF-16, so two bytes per char; request and response bodies dominate.
    private static long EstimateBytes(ApiHistoryEntry entry) =>
        2L * ((entry.Response.RawBody?.Length ?? 0) + (entry.Request.Body?.Length ?? 0));

    private static ApiResponse CreateErrorResponse(ApiRequest request, int statusCode, string error)
    {
        return new ApiResponse
        {
            StatusCode = statusCode,
            StatusDescription = error,
            Request = request,
        };
    }
}
