using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App.Handlers;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Utilities;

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
    private readonly GuiRequestCancellation _cancellations = new();
    private readonly MessageGate _gate;
    private Func<string, JsonElement, Task>? _fallbackHandler;

    public MessageDispatcher(IMessageTransport transport, MessageGate? gate = null)
    {
        _transport = transport;
        _gate = gate ?? MessageGate.AllowAll;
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
    /// Register a handler for a specific message type. A second registration for the same type
    /// is a wiring bug — the first handler would be silently replaced and its feature would stop
    /// answering — so it throws rather than letting the last-registered handler win.
    /// </summary>
    public void RegisterHandler(string messageType, Func<JsonElement, Task> handler)
    {
        if (!_handlers.TryAdd(messageType, handler))
            throw new InvalidOperationException(
                $"A handler for message type '{messageType}' is already registered.");
    }

    /// <summary>
    /// Set a fallback handler called when no registered handler matches.
    /// </summary>
    public void SetFallbackHandler(Func<string, JsonElement, Task> handler)
        => _fallbackHandler = handler;

    /// <summary>
    /// Parse and dispatch an incoming message.
    /// </summary>
    /// <summary>A handler's synchronous prefix longer than this is logged by name.</summary>
    private static readonly TimeSpan SlowDispatchThreshold = TimeSpan.FromMilliseconds(250);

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

            // TryGetProperty throws InvalidOperationException on a non-object root ([], null, 1),
            // which the JsonException catch below does not cover.
            if (root.ValueKind != JsonValueKind.Object)
            {
                SendError("Message must be a JSON object", "invalid_message", default, null);
                return;
            }

            if (root.TryGetProperty("requestId", out var reqEl) && reqEl.ValueKind == JsonValueKind.String)
                requestId = reqEl.GetString();

            if (!root.TryGetProperty("type", out var typeElement))
            {
                SendError("Missing 'type' in message", "invalid_message", default, requestId);
                return;
            }

            // A non-string `type` ({"type":1}) used to throw InvalidOperationException out of
            // GetString(), past the JsonException catch below, onto the transport read thread.
            if (typeElement.ValueKind != JsonValueKind.String || typeElement.GetString() is not { Length: > 0 } type)
            {
                SendError("Invalid 'type' in message", "invalid_message", default, requestId);
                return;
            }
            // Clone the payload: `doc` (and its pooled buffer) is disposed when this method
            // returns, but HandleMessageAsync runs fire-and-forget afterwards — using the
            // original element would be a use-after-free of the JsonDocument buffer.
            var payload = root.TryGetProperty("payload", out var payloadElement)
                ? payloadElement.Clone()
                : default;

            // Parse is done; everything after this is the synchronous prefix of the handler.
            if (PerfTrace.IsEnabled) PerfTrace.RecordSince("msg.parse", dispatchStart, PerfKey(type));

            // The gate comes before everything that can act on a message: rpc:cancel, the registered
            // handlers and the fallback (which takes plugin:* and anything unclaimed). See MessageGate.
            if (!_gate.Allows(type))
            {
                DiagnosticLog.Log($"[MessageDispatcher] refused by the gate: {LoggableType(type)}");
                SendError("Not allowed", "forbidden", RequestIds.From(payload), requestId);
                return;
            }

            // Handled here, on the read thread, and answered with nothing: the frontend has
            // already settled the request it abandons. See GuiRequestCancellation.
            if (type == GuiRequestCancellation.CancelType)
            {
                _cancellations.Cancel(RequestIds.From(payload).CorrelationId);
                return;
            }

            // Fire-and-forget: handlers run concurrently so a slow one (e.g. a 120s
            // workspace:connect that awaits the bridge) doesn't block unrelated input.
            // Per-stream ordering (PTY input/resize) is enforced downstream by the
            // session's execution queue, not here.
            // Payload-level ids are what the frontend actually stamps (the envelope-level
            // requestId above is only ever set by internal callers). Read them here so dispatch can
            // heartbeat the request and stamp any error it emits without every handler opting in.
            UiThread.WarnIfCurrent($"dispatch {type}");
            var syncStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _ = HandleMessageAsync(type, payload, requestId, RequestIds.From(payload));
            // The synchronous prefix of a handler holds THIS thread, and with it every later message
            // and heartbeat. Named when it is long, so a stall is a log line, not a mystery: a
            // reconnect once kept the read loop from a pty:resolveCommand for over 10s.
            var held = System.Diagnostics.Stopwatch.GetElapsedTime(syncStart);
            if (held > SlowDispatchThreshold)
            {
                ThreadPool.GetAvailableThreads(out var workers, out _);
                DiagnosticLog.Log($"[MessageDispatcher] slow dispatch: {type} held the read thread {held.TotalMilliseconds:0}ms " +
                    $"(pool threads={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} available={workers})");
            }
        }
        catch (JsonException ex)
        {
            // The parser's message quotes the offending input, which is the client's own — but
            // the detail belongs in the log, and the reply is the same shape as every other error.
            DiagnosticLog.Log($"[MessageDispatcher] Invalid JSON in inbound message: {ex}");
            SendError("Invalid JSON in message", "invalid_json", default, requestId);
        }
        finally
        {
            if (PerfTrace.IsEnabled) PerfTrace.RecordSince("msg.dispatch", dispatchStart);
        }
    }

    /// <summary>
    /// A client-supplied type as it may be logged: at most 64 characters, letters, digits and <c>:._-</c>
    /// only, so a refused message cannot write anything else into the log.
    /// </summary>
    internal static string LoggableType(string type)
    {
        var clean = new string(type.Take(64).Select(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '.' or '_' or '-' ? c : '?').ToArray());
        return type.Length > 64 ? clean + "…" : clean;
    }

    /// <summary>The perf bucket key for every message type no handler is registered for.</summary>
    internal const string UnregisteredPerfKey = "(unregistered)";

    /// <summary>
    /// The perf key for an inbound type: the type itself when a handler is registered for it, else
    /// one shared key. The type is client-supplied, and keying a bucket by it gave whoever could
    /// reach the transport one ~128 KB ring per type they invented.
    /// </summary>
    private string PerfKey(string type) => _handlers.ContainsKey(type) ? type : UnregisteredPerfKey;

    private async Task HandleMessageAsync(string type, JsonElement payload, string? requestId,
        RequestIds ids)
    {
        // Deadline-on-silence for the GUI->frontend hop. Null for fire-and-forget messages, so
        // the per-keystroke pty:input path allocates nothing. See GuiRequestProgress.
        await using var progress = GuiRequestProgress.Begin(Send, ids.CorrelationId, type);
        // Registered before the first await, so an rpc:cancel read right after this message finds
        // it; ambient from here for the handler (GuiRequestCancellation.Token).
        using var cancellation = _cancellations.Begin(ids.CorrelationId);

        // Backend-side service time for this message, keyed by type. This is the single
        // inbound chokepoint, so one site covers every journey (pty:input keystrokes,
        // execute, workspace:connect) on every transport.
        using var _perf = PerfTrace.Span("msg.in", PerfKey(type));
        try
        {
            // Log execution-related messages for diagnostics. Exclude pty:input: it fires
            // per keystroke and would flood the log (and, pre-buffering, cost a sync file
            // round-trip on every key). The session's execution queue and PtyMessageHandler
            // already trace input where it matters.
            if (type != "pty:input" &&
                (type.StartsWith("pty:") || type.StartsWith("workspace:") || type == "createSession"))
                DiagnosticLog.Log($">> {type}: {PayloadLog.Shape(payload)}");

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
                SendUnknownType(type, ids, requestId);
            }
        }
        catch (OperationCanceledException) when (cancellation?.Token.IsCancellationRequested == true)
        {
            // The frontend abandoned this request (rpc:cancel) and has already settled it.
        }
        catch (Exception ex)
        {
            // The detail stays on this side of the wire: an unhandled exception's message is the
            // one channel through which paths, hosts and inner RPC text would otherwise reach the
            // client without anyone deciding to send them.
            DiagnosticLog.Log($"Handler for '{type}' threw: {ex}");
            Telemetry.AppTelemetry.Error(ex);
            SendError($"Error handling '{type}': {ErrorSanitizer.ForClient(ex)}", "handler_error", ids, requestId);
        }
    }

    /// <summary>
    /// Answers a message no handler claims with the structured <c>unknown_type</c> error, stamped
    /// with every id the payload carried. A fallback handler that does not recognise the type
    /// calls this rather than composing its own error: the router always installs a fallback (for
    /// <c>plugin:*</c>), so without it the dispatcher's own unknown-type branch never ran in
    /// production and the two paths had drifted — one with a <c>code</c>, one without.
    /// </summary>
    public void ReplyUnknownType(string type, JsonElement payload)
        => SendUnknownType(type, RequestIds.From(payload), envelopeRequestId: null);

    private void SendUnknownType(string type, RequestIds ids, string? envelopeRequestId)
        => SendError($"Unknown message type: {type}", "unknown_type", ids, envelopeRequestId);

    /// <summary>
    /// Send a typed message to the frontend.
    /// </summary>
    public void Send(string type, object payload)
    {
        var message = new { type, payload };
        var json = JsonSerializer.Serialize(message, _jsonOptions);
        _transport.Send(json);
    }

    // Structured error: carries a stable `code` plus every id the inbound payload carried, so the
    // frontend can tie the failure to the request instead of guessing. The frontend routes the
    // generic `error` type ONLY by payload-level correlation id (rpc.ts), and it never sets the
    // envelope requestId — so an error stamped with the envelope id alone reached nobody, and the
    // request it answered timed out instead. The envelope id is kept as a fallback for internal
    // callers that do set it.
    private void SendError(string error, string code, RequestIds ids, string? envelopeRequestId = null)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["message"] = error,
            ["code"] = code,
        };
        ids.MergeInto(payload);
        if (envelopeRequestId is not null && !payload.ContainsKey(RequestCorrelation.Legacy))
            payload[RequestCorrelation.Legacy] = envelopeRequestId;
        Send("error", payload);
    }

    /// <summary>Correlated requests whose handlers are still running. Test seam.</summary>
    internal int InFlightRequestCount => _cancellations.Count;

    public void Dispose()
    {
        _transport.MessageReceived -= HandleMessage;
    }
}
