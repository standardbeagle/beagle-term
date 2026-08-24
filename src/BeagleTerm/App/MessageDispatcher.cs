using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App.Handlers;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App;

/// <summary>
/// Dispatches incoming messages to registered handlers and provides
/// message sending capabilities. No service references, no event wiring.
/// </summary>
internal sealed class MessageDispatcher : IDisposable
{
    private readonly IMessageTransport _transport;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = new();
    private readonly MessageSender _messageSender;
    private Func<string, JsonElement, Task>? _fallbackHandler;

    public MessageDispatcher(IMessageTransport transport)
    {
        _transport = transport;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        _messageSender = new MessageSender(transport, _jsonOptions);
        _transport.MessageReceived += HandleMessage;
    }

    /// <summary>
    /// The message sender exposed to handlers for outbound messages.
    /// </summary>
    public MessageSender Sender => _messageSender;

    /// <summary>
    /// The JSON serializer options used for message serialization.
    /// </summary>
    internal JsonSerializerOptions JsonOptions => _jsonOptions;

    /// <summary>
    /// Register a handler for a specific message type.
    /// </summary>
    public void RegisterHandler(string messageType, Func<JsonElement, Task> handler)
        => _handlers[messageType] = handler;

    /// <summary>
    /// Set a fallback handler called when no registered handler matches.
    /// </summary>
    public void SetFallbackHandler(Func<string, JsonElement, Task> handler)
        => _fallbackHandler = handler;

    /// <summary>
    /// Parse and dispatch an incoming message.
    /// </summary>
    public void HandleMessage(string message)
    {
        // Runs on the transport read thread, so everything here is head-of-line for every
        // later message — including the next keystroke.
        //
        // Two spans, because they have very different causes:
        //   msg.parse    — JSON parse + payload clone only.
        //   msg.dispatch — parse PLUS however far HandleMessageAsync gets synchronously.
        //     Despite being invoked fire-and-forget, an async method runs on the CALLING
        //     thread until its first genuine await, so a handler that does synchronous work
        //     (or whose awaits all complete synchronously) blocks this loop for its full
        //     duration. A large gap between these two spans is that blocking.
        var dispatchStart = PerfTrace.IsEnabled ? PerfTrace.Now() : 0L;
        string? requestId = null;
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;

            if (root.TryGetProperty("requestId", out var reqEl) && reqEl.ValueKind == JsonValueKind.String)
                requestId = reqEl.GetString();

            if (!root.TryGetProperty("type", out var typeElement))
            {
                SendError("Missing 'type' in message", "invalid_message", requestId);
                return;
            }

            var type = typeElement.GetString();
            // Clone the payload: `doc` (and its pooled buffer) is disposed when this method
            // returns, but HandleMessageAsync runs fire-and-forget afterwards — using the
            // original element would be a use-after-free of the JsonDocument buffer.
            var payload = root.TryGetProperty("payload", out var payloadElement)
                ? payloadElement.Clone()
                : default;

            // Parse is done; everything after this is the synchronous prefix of the handler.
            if (PerfTrace.IsEnabled) PerfTrace.RecordSince("msg.parse", dispatchStart, type);

            // Fire-and-forget: handlers run concurrently so a slow one (e.g. a 120s
            // workspace:connect that awaits the bridge) doesn't block unrelated input.
            // Per-stream ordering (PTY input/resize) is enforced downstream by the
            // session's execution queue, not here.
            // Payload-level correlation is what the frontend actually stamps (the envelope-level
            // requestId above is only ever set by internal callers). Read it here so dispatch can
            // heartbeat the request without every handler having to opt in.
            _ = HandleMessageAsync(type!, payload, requestId, RequestCorrelation.From(payload));
        }
        catch (JsonException ex)
        {
            SendError($"Invalid JSON: {ex.Message}", "invalid_json", requestId);
        }
        finally
        {
            if (PerfTrace.IsEnabled) PerfTrace.RecordSince("msg.dispatch", dispatchStart);
        }
    }

    private async Task HandleMessageAsync(string type, JsonElement payload, string? requestId,
        string? correlationId)
    {
        // Deadline-on-silence for the GUI->frontend hop. Null for fire-and-forget messages, so
        // the per-keystroke pty:input path allocates nothing. See GuiRequestProgress.
        await using var progress = GuiRequestProgress.Begin(Send, correlationId, type);

        // Backend-side service time for this message, keyed by type. This is the single
        // inbound chokepoint, so one site covers every journey (pty:input keystrokes,
        // execute, workspace:connect) on every transport.
        using var _perf = PerfTrace.Span("msg.in", type);
        try
        {
            // Log execution-related messages for diagnostics. Exclude pty:input: it fires
            // per keystroke and would flood the log (and, pre-buffering, cost a sync file
            // round-trip on every key). The session's execution queue and PtyMessageHandler
            // already trace input where it matters.
            if (type != "pty:input" &&
                (type.StartsWith("pty:") || type.StartsWith("workspace:") || type == "createSession"
                 || type == "execute" || type == "cancel"))
                DiagnosticLog.Log($">> {type}: {payload}");

            if (_handlers.TryGetValue(type, out var handler))
            {
                await handler(payload);
            }
            else if (_fallbackHandler is not null)
            {
                await _fallbackHandler(type, payload);
            }
            else
            {
                SendError($"Unknown message type: {type}", "unknown_type", requestId);
            }
        }
        catch (Exception ex)
        {
            SendError($"Error handling '{type}': {ex.Message}", "handler_error", requestId);
        }
    }

    /// <summary>
    /// Send a typed message to the frontend.
    /// </summary>
    public void Send(string type, object payload)
    {
        var message = new { type, payload };
        var json = JsonSerializer.Serialize(message, _jsonOptions);
        _transport.Send(json);
    }

    // Structured error: carries a stable `code` and, when the inbound message had one, the
    // `requestId` so the frontend can tie the failure to the request instead of guessing.
    private void SendError(string error, string code = "error", string? requestId = null)
    {
        Send("error", new { message = error, code, requestId });
    }

    public void Dispose()
    {
        _transport.MessageReceived -= HandleMessage;
    }
}
