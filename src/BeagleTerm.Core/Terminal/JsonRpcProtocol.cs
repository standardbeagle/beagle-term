using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Terminal;

/// <summary>
/// JSON-RPC 2.0 protocol types and helpers for newline-delimited communication.
/// </summary>
public static class JsonRpcProtocol
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    /// <summary>The options every frame is written with, for a caller that writes a frame by hand (ObjectRowFrames).</summary>
    internal static JsonSerializerOptions SerializerOptions => JsonOptions;

    // Standard JSON-RPC 2.0 error codes
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    // Custom error codes
    public const int AuthRequired = -32000;
    public const int AuthFailed = -32001;

    /// <summary>A frame over the wire's limit was not sent.</summary>
    public const int FrameTooLarge = -32050;

    /// <summary>
    /// An attach named an agent session this daemon has no record of. The only code a client may
    /// read as "gone" — every other attach failure is "could not verify" and must keep the
    /// desktop's linkage.
    /// </summary>
    public const int SessionGone = -32030;

    /// <summary>
    /// A <c>psremote://</c> connect whose profile asks for a prompted credential, sent without one
    /// (or with one the host refused). The GUI answers by prompting and connecting again with
    /// <c>credential</c>; the message says which host and why.
    /// </summary>
    public const int CredentialRequired = -32040;

    /// <summary>
    /// Attempts to parse a JSON-RPC request from a line of text.
    /// Returns null if parsing fails.
    /// </summary>
    public static JsonRpcRequest? TryParseRequest(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            // jsonrpc field must be "2.0"
            if (!root.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0")
                return null;

            // method is required
            if (!root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                return null;

            // id is optional (notification if absent)
            object? id = null;
            if (root.TryGetProperty("id", out var idElement))
            {
                id = idElement.ValueKind switch
                {
                    JsonValueKind.Number => idElement.GetInt64(),
                    JsonValueKind.String => idElement.GetString(),
                    JsonValueKind.Null => null,
                    _ => null
                };
            }

            // params is optional
            JsonElement? paramsElement = null;
            if (root.TryGetProperty("params", out var p))
            {
                paramsElement = p.Clone();
            }

            return new JsonRpcRequest(id, method.GetString()!, paramsElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Serializes a successful JSON-RPC response.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "JSON-RPC uses Dictionary<string, object?> with primitive values")]
    public static string SerializeResponse(object? id, object? result)
    {
        var response = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };
        return JsonSerializer.Serialize(response, JsonOptions);
    }

    /// <summary>
    /// The UTF-8 byte length of <paramref name="value"/> exactly as this protocol would write it
    /// (same options, same encoder and escaping). For handlers that must budget a reply by what
    /// actually goes on the wire rather than by raw payload size.
    /// </summary>
    /// <summary>A value as it would appear inside a message on the wire (same options): for a record kept beside the wire, such as the event log.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serializes the same contract types a notification does")]
    public static string SerializeValue<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Budgeting serializes the same contract types the response does")]
    public static int SerializedUtf8Length<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions).Length;

    /// <summary>
    /// <see cref="SerializedUtf8Length{T}"/> for a caller measuring many values in a row (a
    /// <c>db.query</c> reply budgets every cell): one reused <see cref="Utf8JsonWriter"/> over a
    /// writer that counts the bytes and keeps none, so a measurement allocates no array of the
    /// value's size. Same options and encoder as the protocol, so the count is identical.
    /// Not thread-safe: one per caller.
    /// </summary>
    public sealed class Utf8LengthMeter
    {
        private readonly CountingBufferWriter _sink = new();
        private readonly Utf8JsonWriter _writer;

        public Utf8LengthMeter()
        {
            // Everything that changes the BYTES the serializer writes comes from the protocol's own
            // options; MaxDepth and validation only decide whether it throws.
            _writer = new Utf8JsonWriter(_sink, new JsonWriterOptions
            {
                Encoder = JsonOptions.Encoder,
                Indented = JsonOptions.WriteIndented,
                MaxDepth = JsonOptions.MaxDepth == 0 ? 64 : JsonOptions.MaxDepth,
                SkipValidation = true,
            });
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Budgeting serializes the same contract types the response does")]
        public int Measure<T>(T value)
        {
            _sink.Count = 0;
            _writer.Reset(_sink);
            JsonSerializer.Serialize(_writer, value, JsonOptions);
            _writer.Flush();
            return checked((int)_sink.Count);
        }

        /// <summary>Hands out one scratch buffer over and over and counts what is committed to it.</summary>
        private sealed class CountingBufferWriter : System.Buffers.IBufferWriter<byte>
        {
            private byte[] _scratch = new byte[4096];
            public long Count;

            public void Advance(int count) => Count += count;

            public Memory<byte> GetMemory(int sizeHint = 0) => Scratch(sizeHint);

            public Span<byte> GetSpan(int sizeHint = 0) => Scratch(sizeHint);

            private byte[] Scratch(int sizeHint)
            {
                if (sizeHint > _scratch.Length)
                    _scratch = new byte[Math.Max(sizeHint, _scratch.Length * 2)];
                return _scratch;
            }
        }
    }

    /// <summary>
    /// Serializes a JSON-RPC error response.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "JSON-RPC uses Dictionary<string, object?> with primitive values")]
    public static string SerializeErrorResponse(object? id, int code, string message, object? data = null)
    {
        var error = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["message"] = message
        };
        if (data != null)
            error["data"] = data;

        var response = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = error
        };
        return JsonSerializer.Serialize(response, JsonOptions);
    }

    /// <summary>
    /// Serializes a JSON-RPC notification (no id, no response expected).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "JSON-RPC uses Dictionary<string, object?> with primitive values")]
    public static string SerializeNotification(string method, object? @params = null)
    {
        var notification = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (@params != null)
            notification["params"] = @params;

        return JsonSerializer.Serialize(notification, JsonOptions);
    }

    /// <summary>
    /// Serializes a JSON-RPC request (client-side: has id, expects response).
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "JSON-RPC uses Dictionary<string, object?> with primitive values")]
    public static string SerializeRequest(object id, string method, object? @params = null)
    {
        var request = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (@params != null)
            request["params"] = @params;

        return JsonSerializer.Serialize(request, JsonOptions);
    }

    /// <summary>
    /// Attempts to parse a JSON-RPC response from a line of text.
    /// Returns null if the line is not a valid JSON-RPC response.
    /// </summary>
    public static JsonRpcResponse? TryParseResponse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (!root.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0")
                return null;

            // Must have "id" to be a response (not a notification)
            if (!root.TryGetProperty("id", out var idElement))
                return null;

            object? id = idElement.ValueKind switch
            {
                JsonValueKind.Number => idElement.GetInt64(),
                JsonValueKind.String => idElement.GetString(),
                _ => null
            };

            // Either "result" or "error" must be present
            JsonElement? result = null;
            JsonRpcError? error = null;

            if (root.TryGetProperty("result", out var r))
            {
                result = r.Clone();
            }
            else if (root.TryGetProperty("error", out var e))
            {
                var code = e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number
                    ? c.GetInt32() : InternalError;
                var message = e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "Unknown error" : "Unknown error";
                JsonElement? data = e.TryGetProperty("data", out var d) ? d.Clone() : null;
                error = new JsonRpcError(code, message, data);
            }

            return new JsonRpcResponse(id, result, error);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Represents a parsed JSON-RPC 2.0 request.
/// </summary>
public sealed record JsonRpcRequest(object? Id, string Method, JsonElement? Params)
{
    /// <summary>
    /// Whether this is a notification (no id, no response expected).
    /// </summary>
    public bool IsNotification => Id is null;

    /// <summary>
    /// Gets a string parameter by name, or null if not present.
    /// </summary>
    public string? GetStringParam(string name)
    {
        if (Params is not { } p || p.ValueKind != JsonValueKind.Object)
            return null;
        return p.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
    }

    /// <summary>
    /// Gets the params element for a given name.
    /// </summary>
    public JsonElement? GetParam(string name)
    {
        if (Params is not { } p || p.ValueKind != JsonValueKind.Object)
            return null;
        return p.TryGetProperty(name, out var val) ? val : null;
    }
}

/// <summary>
/// Represents a parsed JSON-RPC 2.0 response.
/// </summary>
public sealed record JsonRpcResponse(object? Id, JsonElement? Result, JsonRpcError? Error)
{
    public bool IsError => Error is not null;
}

/// <summary>
/// Represents a JSON-RPC 2.0 error object. <paramref name="Data"/> is the optional structured
/// member (JSON-RPC 2.0 §5.1); a refusal that wants to tell the caller something machine-readable
/// — the client id that holds a session, say — puts it here rather than in the message text.
/// </summary>
public sealed record JsonRpcError(int Code, string Message, JsonElement? Data = null);
