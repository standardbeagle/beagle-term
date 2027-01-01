using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// JSON-RPC methods of the HTTP client capability: the Postman-style request panel. It is opened on
/// purpose — <c>bctl http</c>, the MCP <c>http_request</c> tool, the panel itself — and never by a
/// typed <c>curl</c> / <c>wget</c>, which always runs the real program. Every method runs on the host
/// of the session (or the terminal) it is sent for, so a request from a WSL or SSH session goes out
/// from that host, and its collections and environments are that host's files.
/// </summary>
public static class HttpCapabilityMethods
{
    /// <summary>Send a request (variables and secrets resolved on the host). Cancellable.</summary>
    public const string Send = "http.send";

    /// <summary>The host's recent exchanges, credentials redacted; one entry in full with <c>id</c>.</summary>
    public const string History = "http.history";

    /// <summary>A command line as a request, or why it is not one the panel can take.</summary>
    public const string Parse = "http.parse";

    /// <summary>A request as a curl command line (credentials redacted unless asked for).</summary>
    public const string Format = "http.format";

    /// <summary>
    /// <c>bctl http</c> / MCP <c>http_request</c>: curl- or wget-style argv (or a structured
    /// request) from a terminal of this host. Parsed here; either opened as a panel in the window
    /// beside the calling terminal (pre-filled, not sent) or, with <c>send</c>, sent and answered.
    /// </summary>
    public const string Request = "http.request";

    public const string CollectionsList = "http.collections.list";
    public const string CollectionsSave = "http.collections.save";
    /// <summary>Puts one request into a collection, which keeps every other request it holds.</summary>
    public const string CollectionsSaveRequest = "http.collections.saveRequest";
    public const string CollectionsDelete = "http.collections.delete";
    public const string EnvironmentsList = "http.environments.list";
    public const string EnvironmentsSave = "http.environments.save";
    public const string EnvironmentsDelete = "http.environments.delete";
}

/// <summary>A row of a name/value table (query parameters, headers, form fields, variables).</summary>
public sealed record HttpKeyValue
{
    public string Name { get; init; } = "";
    public string Value { get; init; } = "";
    /// <summary>Unticked rows stay in the definition and are not sent.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>
    /// Its value was a typed credential blanked when the definition was persisted
    /// (<see cref="HttpCredentials.ForPersistence(HttpRequestSpec)"/>); the user re-enters it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Redacted { get; init; }
}

/// <summary>Body modes. <c>raw</c> is text as typed; <c>form</c> is url-encoded fields; <c>multipart</c> is text fields only.</summary>
public static class HttpBodyModes
{
    public const string None = "none";
    public const string Raw = "raw";
    public const string Json = "json";
    public const string Form = "form";
    public const string Multipart = "multipart";

    public static bool IsKnown(string? mode) => mode is None or Raw or Json or Form or Multipart;
}

public sealed record HttpBodySpec
{
    public string Mode { get; init; } = HttpBodyModes.None;
    /// <summary>The text of a raw or JSON body.</summary>
    public string? Text { get; init; }
    /// <summary>
    /// A raw body's media type. Null means curl's own default for <c>-d</c>,
    /// <c>application/x-www-form-urlencoded</c>, unless a Content-Type header says otherwise.
    /// </summary>
    public string? ContentType { get; init; }
    /// <summary>The fields of a form or multipart body.</summary>
    public List<HttpKeyValue> Fields { get; init; } = [];
}

public static class HttpAuthTypes
{
    public const string None = "none";
    public const string Bearer = "bearer";
    public const string Basic = "basic";
    public const string ApiKey = "apiKey";

    public static bool IsKnown(string? type) => type is None or Bearer or Basic or ApiKey;
}

public sealed record HttpAuthSpec
{
    public string Type { get; init; } = HttpAuthTypes.None;
    public string? Token { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? KeyName { get; init; }
    public string? KeyValue { get; init; }
    /// <summary><c>header</c> (default) or <c>query</c>.</summary>
    public string? KeyIn { get; init; }
    /// <summary>A typed secret here (password, token, key value) was blanked when persisted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Redacted { get; init; }
}

/// <summary>
/// An editable request: what the panel shows and what <c>http.send</c> sends. Values may hold
/// <c>{{name}}</c> variables and <c>{{secret:NAME}}</c> references; both are resolved on the host at
/// send time and never written back into this definition.
/// </summary>
public sealed record HttpRequestSpec
{
    public string Method { get; init; } = "GET";
    /// <summary>The URL without its query string; the query is <see cref="Query"/>.</summary>
    public string Url { get; init; } = "";
    public List<HttpKeyValue> Query { get; init; } = [];
    public List<HttpKeyValue> Headers { get; init; } = [];
    public HttpBodySpec Body { get; init; } = new();
    public HttpAuthSpec Auth { get; init; } = new();
    /// <summary>Skip TLS certificate verification (<c>curl -k</c>). Explicit per request, and shown.</summary>
    public bool Insecure { get; init; }
    /// <summary>Follow redirects (<c>curl -L</c>; wget's default).</summary>
    public bool FollowRedirects { get; init; }
    /// <summary>Whole-request deadline (<c>curl -m</c>); null for the client's own.</summary>
    public double? TimeoutSeconds { get; init; }
    /// <summary><c>--compressed</c>: kept so a copied command says so; responses are always decompressed.</summary>
    public bool Compressed { get; init; }
    /// <summary><c>curl -f</c>: a status of 400 or more fails the command (exit 22).</summary>
    public bool FailOnError { get; init; }
    /// <summary>
    /// The fields blanked when this definition was persisted, named for the user ("Authorization
    /// header", "Basic password", "URL password"): what to re-enter. Null when nothing was.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RedactedFields { get; init; }
}

/// <summary>What came back, shaped for the panel. A transport failure has <c>Status</c> 0 and an <c>Error</c>.</summary>
public sealed record HttpResponseView
{
    public int Status { get; init; }
    public string? StatusText { get; init; }
    public double ElapsedMs { get; init; }
    public long SizeBytes { get; init; }
    public string? ContentType { get; init; }
    public List<HttpKeyValue> Headers { get; init; } = [];
    public string? Body { get; init; }
    /// <summary>The body was longer than the panel is shown; <c>SizeBytes</c> is the real size.</summary>
    public bool BodyTruncated { get; init; }
    /// <summary>An allowlisted reason the request failed, or null.</summary>
    public string? Error { get; init; }
    /// <summary>Echo of the request's <c>Insecure</c>, so the response is marked too.</summary>
    public bool Insecure { get; init; }
    /// <summary>Headers the request named were not sent on a redirect to another origin.</summary>
    public bool CredentialsWithheld { get; init; }
}

public sealed record HttpHistoryEntry
{
    public int Id { get; init; }
    public DateTimeOffset At { get; init; }
    public string Method { get; init; } = "";
    public string Url { get; init; } = "";
    public int Status { get; init; }
    public double ElapsedMs { get; init; }
    public long SizeBytes { get; init; }
    public string? Error { get; init; }
    /// <summary>Only on a single-entry read; the list carries none (and redacts nothing it does not carry).</summary>
    public HttpRequestSpec? Request { get; init; }
}

/// <summary>A saved request inside a collection. <c>Folder</c> is a '/'-separated path, empty for the top.</summary>
public sealed record HttpCollectionItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Folder { get; init; } = "";
    public HttpRequestSpec Request { get; init; } = new();
}

public sealed record HttpCollection
{
    public string Name { get; init; } = "";
    public List<HttpCollectionItem> Items { get; init; } = [];
}

/// <summary>
/// Named variables for <c>{{name}}</c>. A value may be <c>{{secret:NAME}}</c>, resolved from the
/// host's leased secrets at send time; a secret's VALUE is refused here, and a typed credential is not
/// kept (<see cref="HttpCredentials.ForPersistence(HttpEnvironment)"/>).
/// </summary>
public sealed record HttpEnvironment
{
    public string Name { get; init; } = "";
    public List<HttpKeyValue> Variables { get; init; } = [];
}
