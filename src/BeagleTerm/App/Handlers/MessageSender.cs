using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Provides Send/SendError to message handlers without exposing the full MessageRouter.
/// </summary>
internal sealed class MessageSender
{
    private readonly IMessageTransport _transport;
    private readonly JsonSerializerOptions _jsonOptions;

    public MessageSender(IMessageTransport transport, JsonSerializerOptions jsonOptions)
    {
        _transport = transport;
        _jsonOptions = jsonOptions;
        // Everything that changes the BYTES the serializer writes comes from the same options, so
        // a frame written here is byte-identical to Send's: same encoder (escaping), no indent,
        // same depth ceiling.
        _frameWriterOptions = new JsonWriterOptions
        {
            Encoder = jsonOptions.Encoder,
            Indented = jsonOptions.WriteIndented,
            MaxDepth = jsonOptions.MaxDepth == 0 ? 64 : jsonOptions.MaxDepth,
            SkipValidation = true,
        };
    }

    // ── The notification fast path (BridgeFastPath) ──────────────────────────────────────────

    private readonly JsonWriterOptions _frameWriterOptions;
    private readonly object _frameLock = new();
    private ArrayBufferWriter<byte>? _frameBuffer;
    private Utf8JsonWriter? _frameWriter;

    /// <summary>Frame buffers bigger than this are dropped after the frame that needed them.</summary>
    private const int RetainedFrameBytes = 1024 * 1024;

    /// <summary>
    /// Sends <c>{"type":type,"payload":{...payload's properties..., sessionId?, executionId?}}</c>,
    /// written straight from the daemon's params element. It is what
    /// <c>Send(type, Deserialize&lt;Dictionary&lt;string, object?&gt;&gt;(payload.GetRawText())</c>
    /// followed by <see cref="CorrelationTuple.MergeInto"/> sends — the same property order,
    /// names (dictionary keys were never renamed by the naming policy) and escaping — without
    /// the raw-text copy, the dictionary of per-value cloned documents and the serializer pass.
    /// Each tuple field is appended only if non-null and absent from the payload, as
    /// <see cref="CorrelationTuple.MergeInto"/> does; both null forwards the payload as is.
    /// </summary>
    /// <param name="payload">Must be a JSON object.</param>
    /// <returns>
    /// False, having sent nothing, when the frame could not be written — the caller then takes
    /// its slow path, so a fault here degrades to the old cost rather than losing the chunk. A
    /// failure of the transport itself is not caught: that send happened, and must not be retried.
    /// </returns>
    internal bool TrySendObjectFrame(string type, JsonElement payload, string? sessionId, string? executionId)
    {
        if (payload.ValueKind != JsonValueKind.Object) return false;

        using var _perf = PerfTrace.Span("msg.out", type);
        string json;
        try
        {
            json = BuildObjectFrame(type, payload, sessionId, executionId);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _frameFailures) == 1)
                DiagnosticLog.Log($"[MessageSender] fast frame for {type} failed, using the slow path: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        Interlocked.Increment(ref _fastFramesSent);
        _transport.Send(json);
        return true;
    }

    private int _frameFailures;
    private long _fastFramesSent;

    /// <summary>Frames sent by <see cref="TrySendObjectFrame"/> (diagnostics and tests).</summary>
    internal long FastFramesSent => Interlocked.Read(ref _fastFramesSent);

    /// <summary>The frame <see cref="TrySendObjectFrame"/> sends (tests compare it with the slow path's).</summary>
    internal string BuildObjectFrame(string type, JsonElement payload, string? sessionId, string? executionId)
    {
        lock (_frameLock)
        {
            var buffer = _frameBuffer ??= new ArrayBufferWriter<byte>(16 * 1024);
            buffer.ResetWrittenCount();
            var writer = _frameWriter ??= new Utf8JsonWriter(buffer, _frameWriterOptions);
            writer.Reset(buffer);
            try
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, type);
                writer.WritePropertyName("payload"u8);
                writer.WriteStartObject();
                foreach (var property in payload.EnumerateObject())
                    property.WriteTo(writer);
                if (sessionId is not null && !payload.TryGetProperty("sessionId"u8, out _))
                    writer.WriteString("sessionId"u8, sessionId);
                if (executionId is not null && !payload.TryGetProperty("executionId"u8, out _))
                    writer.WriteString("executionId"u8, executionId);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.Flush();
                return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }
            finally
            {
                if (buffer.Capacity > RetainedFrameBytes)
                {
                    // One huge frame must not pin its buffer for the life of the window.
                    _frameBuffer = null;
                    _frameWriter = null;
                }
            }
        }
    }

    public void Send(string type, object payload)
    {
        // Serialize + enqueue cost for outbound frames. On the echo path this fires once per
        // PTY output chunk, so it is a direct component of perceived typing latency.
        using var _perf = PerfTrace.Span("msg.out", type);
        var message = new { type, payload };
        var json = JsonSerializer.Serialize(message, _jsonOptions);
        _transport.Send(json);
    }

    /// <summary>
    /// Generic <c>error</c> stamped with every id the originating request carried, so the
    /// frontend can settle the right pending request instead of guessing. There is deliberately
    /// no id-less overload: the frontend routes <c>error</c> solely by correlation id, so an
    /// unstamped one reached nobody, and the two callers it had were silently invisible.
    /// </summary>
    public void SendError(string error, RequestIds ids)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = error };
        ids.MergeInto(payload);
        Send("error", payload);
    }
}
