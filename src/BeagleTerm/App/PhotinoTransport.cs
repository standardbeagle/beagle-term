using Photino.NET;

namespace BeagleTerm.App;

/// <summary>
/// Message transport using Photino's native WebView bridge.
///
/// THE UI THREAD IS NEVER LENT TO A HANDLER, AND NO SENDER WAITS FOR IT.
///
/// Photino raises a web message on the window's UI thread, and <c>PhotinoWindow.Invoke</c> from
/// any other thread blocks until the UI thread has run the work. This transport used to call the
/// dispatcher straight from the message callback and send through <c>Invoke</c>, which meant:
/// <list type="bullet">
/// <item>every handler's synchronous prefix ran on the UI thread — a slow one (a SQLite read, an
/// SSH config preprocess running <c>Match exec</c> probes) froze the whole window for its
/// duration;</item>
/// <item>every send from every thread — replies, <c>rpc:progress</c> heartbeats, PTY output,
/// bridge notifications — parked its thread until the UI thread was free, so a busy UI thread
/// stalled the bridge read loops behind it, and the page, whose timers run in the renderer,
/// failed requests with "no reply and no progress" while the answer sat queued here.</item>
/// </list>
/// Startup restore is where all of it lands at once: every tab connects, verifies and replays
/// its transcript in the same few seconds.
///
/// Both directions now go through a <see cref="SerialMessagePump"/>, the shape the dev
/// <see cref="WebSocketTransport"/> already had: inbound messages are handled in order on one
/// background task, and outbound ones are queued and handed to the UI thread in batches — one
/// <c>Invoke</c> per batch rather than one blocking round trip per message.
/// </summary>
public sealed class PhotinoTransport : IMessageTransport, IDisposable
{
    private readonly INativeChannel _channel;
    private readonly SerialMessagePump _inbound;
    private readonly SerialMessagePump _outbound;

    /// <summary>The window is closing or gone: nothing more may reach <c>SendWebMessage</c>.</summary>
    private volatile bool _closed;

    /// <summary>Nothing reaches <c>SendWebMessage</c> before the page has spoken (<see cref="WebViewStartGate"/>).</summary>
    internal WebViewStartGate StartGate { get; } = new();

    /// <summary>Which inbound messages are the window's own page's; everything else is refused here, before dispatch.</summary>
    internal WindowPageKey PageKey { get; }

    public event Action<string>? MessageReceived;

    /// <summary>Sent after the outbound queue dropped messages; the page reloads on it (messages.ts).</summary>
    internal const string OverflowedNotice = """{"type":"transport:overflowed","payload":{}}""";

    /// <summary>
    /// The characters one <c>Invoke</c> hands the UI thread (256K chars, 512 KB of UTF-16, plus at
    /// most one message). Every message in a batch is a WebView2 post — UTF-8 marshalled and copied
    /// into the renderer — done on the UI thread while it answers nothing else. Batches were
    /// bounded only by count (256), so a transcript replay or a burst of large PTY chunks could
    /// hand it tens of megabytes in one turn. Between batches the UI thread returns to its message
    /// loop, so input and painting interleave with a long replay instead of waiting for all of it.
    /// </summary>
    internal const long MaxBatchChars = 256 * 1024;

    /// <summary>Outbound messages queued for the UI thread and not yet handed to it (diagnostics).</summary>
    internal int OutboundPending => _outbound.Pending;

    /// <summary>Outbound characters queued for the UI thread and not yet handed to it (diagnostics).</summary>
    internal long OutboundPendingChars => _outbound.PendingChars;

    /// <summary>What this transport needs of the window: its UI thread, its outbound side, and its message logging.</summary>
    internal interface INativeChannel
    {
        void Invoke(Action work);
        void Send(string message);
        int LogVerbosity { get; set; }
    }

    private sealed class WindowChannel(PhotinoWindow window) : INativeChannel
    {
        public void Invoke(Action work) => window.Invoke(work);
        public void Send(string message) => window.SendWebMessage(message);
        public int LogVerbosity { get => window.LogVerbosity; set => window.LogVerbosity = value; }
    }

    /// <param name="ownOrigin">The window shows the packaged page, which reads half its key from our origin (<see cref="WindowPageKey"/>).</param>
    public PhotinoTransport(PhotinoWindow window, bool ownOrigin = true) : this(new WindowChannel(window), ownOrigin)
        => window.RegisterWebMessageReceivedHandler(OnMessageReceived);

    internal PhotinoTransport(INativeChannel channel, bool ownOrigin = true)
    {
        _channel = channel;
        PageKey = new WindowPageKey(ownOrigin: ownOrigin);
        _inbound = new SerialMessagePump("PhotinoTransport.inbound", DeliverInbound);
        // A message the outbound pump refuses is gone — a reply, a completion, a slice of a PTY
        // stream — and the page cannot see the gap. Over WebSocket the same overflow reaps the
        // client, and its reconnect restores the page from the backend; this native bridge has no
        // reconnect, so the pump tells the page to reload instead, once the backlog has drained.
        _outbound = new SerialMessagePump("PhotinoTransport.outbound", DeliverOutbound,
            lossNotice: OverflowedNotice, maxBatchChars: MaxBatchChars);
    }

    internal void OnMessageReceived(object? sender, string message)
    {
        // Any message proves the web view exists, which is all the gate asks.
        StartGate.PageSpoke();
        var admitted = PageKey.Admit(message, out var replyDue);
        if (replyDue && !_outbound.Post(PageKey.Reply)) PageKey.ReplyTaken();
        if (admitted is not null) _inbound.Post(admitted);
    }

    private void DeliverInbound(IReadOnlyList<string> batch)
    {
        foreach (var message in batch)
        {
            try { MessageReceived?.Invoke(message); }
            catch (Exception ex) { DiagnosticLog.Log($"[PhotinoTransport] inbound handler threw: {ex}"); }
        }
    }

    private void DeliverOutbound(IReadOnlyList<string> batch)
    {
        // SendWebMessage marshals itself, but inside this Invoke it runs inline (Photino skips the
        // marshal on the UI thread), so the whole batch costs one round trip.
        // Not before the page has spoken: a web view that failed to start is null natively, and a send
        // to it is an access violation (WebViewStartGate). The pump's queue holds the messages meanwhile.
        // The key reply has left the queue, whatever becomes of this batch: the next hello is answered again.
        if (batch.Any(message => ReferenceEquals(message, PageKey.Reply))) PageKey.ReplyTaken();
        if (!StartGate.WaitForPage()) return;
        _channel.Invoke(() =>
        {
            foreach (var message in batch)
            {
                // Asked before each one: on Linux a send runs the window's event loop until the page has answered, and the
                // window can close in there. A web view that is gone never answers, and the app then never ended.
                if (_closed) return;
                try
                {
                    if (ReferenceEquals(message, PageKey.Reply)) SendPageKey();
                    else _channel.Send(message);
                }
                catch (Exception ex) { DiagnosticLog.Log($"[PhotinoTransport] send failed: {ex.Message}"); }
            }
        });
    }

    /// <summary>Sends the top document its half of the key with Photino's own logging off: at verbosity 1 it prints every message.</summary>
    private void SendPageKey()
    {
        var verbosity = _channel.LogVerbosity;
        _channel.LogVerbosity = 0;
        try { _channel.Send(PageKey.Reply); }
        finally { _channel.LogVerbosity = verbosity; }
    }

    /// <summary>
    /// Send a message to the frontend. Thread-safe and non-blocking: the message is queued and
    /// delivered in order by the outbound pump.
    /// </summary>
    public void Send(string message) => _outbound.Post(message);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Photino transport is already started when window is created
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _closed = true;
        // First: a pump blocked on the gate would otherwise hold its own dispose.
        StartGate.Dispose();
        _inbound.Dispose();
        _outbound.Dispose();
        return Task.CompletedTask;
    }

    public void Dispose() => StopAsync();
}
