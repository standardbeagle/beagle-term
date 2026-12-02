namespace BeagleTerm.PowerShell.Api;

/// <summary>
/// Authentication strategy for an API session
/// </summary>
public enum ApiAuthStrategy
{
    None,
    Bearer,
    Basic,
    ApiKey
}

/// <summary>
/// Where to place the API key in the request
/// </summary>
public enum ApiKeyLocation
{
    Header,
    Query
}

/// <summary>
/// Authentication configuration for an API session
/// </summary>
public record ApiAuthConfig
{
    public required ApiAuthStrategy Strategy { get; init; }
    public string? Token { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? ApiKeyName { get; init; }
    public string? ApiKeyValue { get; init; }
    public ApiKeyLocation ApiKeyLocation { get; init; }
}

/// <summary>
/// A named API session with base URL, authentication, and default headers
/// </summary>
public record ApiSession
{
    public required string Name { get; init; }
    public required string BaseUrl { get; init; }
    public ApiAuthConfig? Auth { get; init; }
    public Dictionary<string, string> DefaultHeaders { get; init; } = new();
    public required DateTime Created { get; init; }
}

/// <summary>
/// An outbound HTTP request with method, URI, headers, and body
/// </summary>
public record ApiRequest
{
    public required string Method { get; init; }
    public required string Uri { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new();
    public string? Body { get; init; }
    public string? ContentType { get; init; }
    public string? SessionName { get; init; }

    /// <summary>
    /// Send the session's authentication and default headers even though the request goes to a
    /// different origin than the session's base URL. Off by default: a session's credentials
    /// belong to the API it was created for, and an absolute URL (pasted from a response, a
    /// redirect target, a typo) must not carry them somewhere else.
    /// </summary>
    public bool AllowCrossOriginCredentials { get; init; }

    /// <summary>
    /// Skip TLS certificate verification for THIS request (<c>curl -k</c>). Never a session or
    /// client default: the request that asks for it is the only one that gets it.
    /// </summary>
    public bool Insecure { get; init; }

    /// <summary>
    /// Follow 3xx redirects (each hop re-checked for credentials). On by default, which is what
    /// <c>Invoke-Api</c> has always done; <c>curl</c> without <c>-L</c> returns the 3xx itself.
    /// </summary>
    public bool FollowRedirects { get; init; } = true;
}

/// <summary>
/// Timing breakdown for an HTTP request/response cycle
/// </summary>
public record ApiTimingInfo
{
    public TimeSpan DnsLookup { get; init; }
    public TimeSpan TcpConnect { get; init; }
    public TimeSpan TlsHandshake { get; init; }
    public TimeSpan RequestSend { get; init; }
    public TimeSpan ServerProcessing { get; init; }
    public TimeSpan ContentDownload { get; init; }
    public required TimeSpan Total { get; init; }
}

/// <summary>
/// An HTTP response with status, headers, body, timing, and the originating request
/// </summary>
public record ApiResponse
{
    public required int StatusCode { get; init; }
    public string? StatusDescription { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new();
    public object? Body { get; init; }
    public string? RawBody { get; init; }
    public string? ContentType { get; init; }
    public long? ContentLength { get; init; }
    public ApiTimingInfo? Timing { get; init; }
    public ApiRequest? Request { get; init; }

    /// <summary>
    /// True when the session had authentication or default headers and they were NOT sent because
    /// the request's origin is not the session's. Lets a caller explain an unexpected 401.
    /// </summary>
    public bool CredentialsWithheld { get; init; }
}

/// <summary>
/// A timestamped entry in the API request/response history
/// </summary>
public record ApiHistoryEntry
{
    public required int Id { get; init; }
    public required DateTime Timestamp { get; init; }
    public required ApiRequest Request { get; init; }
    public required ApiResponse Response { get; init; }
}
