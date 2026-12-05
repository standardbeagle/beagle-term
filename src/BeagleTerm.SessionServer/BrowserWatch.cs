using System.Text.Json.Nodes;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One subscriber to one browser panel's telemetry (<c>browser.watch</c>, docs/features/browser-watch.md).
/// Like a screen watcher (<see cref="ScreenWatcher"/>) it owns a bounded queue drained by its own writer
/// task, so a watcher that reads slowly costs the panel and the other watchers nothing: an offer never
/// waits. Two things are its own:
///
/// <list type="bullet">
/// <item><b>Coalescing.</b> A console line identical to the last one still waiting in the queue (same level,
/// text and source) is folded into it as <c>repeat</c>, as a browser's console shows "repeated N times"; a
/// page logging in a loop costs one queued line.</item>
/// <item><b>Resync.</b> A line that does not fit empties the queue, and a <c>resync</c> marker takes its place
/// carrying how many lines were <c>lost</c> and where the page is now (address, title, load state). The
/// dropped lines' numbers are not reused, so the jump in <c>seq</c> is visible, and the line after a jump
/// is always that marker.</item>
/// </list>
/// </summary>
internal sealed class BrowserWatcher
{
    /// <summary>Lines a watcher may have queued and unwritten. Past it the queue is emptied and a resync sent.</summary>
    internal const int QueueCapacity = 256;

    private sealed class Line(JsonObject ev, long seq, long at, string? coalesceKey)
    {
        public JsonObject Event { get; } = ev;
        public long Seq { get; } = seq;
        public long At { get; } = at;
        public string? CoalesceKey { get; } = coalesceKey;
        public int Repeat { get; set; } = 1;
    }

    public string Id { get; }
    public string ClientId { get; }
    public IReadOnlySet<string> Types { get; }
    public bool Bodies { get; }

    private readonly object _gate = new();
    private readonly LinkedList<Line> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Func<string, Task> _write;
    private readonly TimeProvider _time;
    private readonly int _capacity;
    private long _seq;
    private bool _closed;   // nothing more is accepted
    private bool _aborted;  // the writer stops without writing what is queued
    private long _written;

    /// <summary>Lines written to the client so far (tests and diagnostics).</summary>
    internal long Written => Interlocked.Read(ref _written);

    /// <summary>Lines waiting to be written (tests).</summary>
    internal int Queued { get { lock (_gate) return _queue.Count; } }

    /// <summary>Set when the writer has stopped (written out after a close, aborted, or the client failed).</summary>
    internal Task Finished => _finished.Task;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="write">Sends one serialized notification to the client. May be slow; only the drain awaits it.</param>
    public BrowserWatcher(string id, string clientId, IReadOnlySet<string> types, bool bodies, Func<string, Task> write,
        TimeProvider time, int capacity = QueueCapacity)
    {
        Id = id;
        ClientId = clientId;
        Types = types;
        Bodies = bodies;
        _write = write;
        _time = time;
        _capacity = Math.Max(2, capacity);
    }

    public void Start() => _ = Task.Run(DrainAsync);

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string? CoalesceKeyOf(JsonObject ev)
    {
        if ((string?)ev["type"] != "console") return null;
        return (string?)ev["level"] + "\u0001" + (string?)ev["text"] + "\u0001" + ev["source"]?.ToJsonString();
    }

    /// <summary>
    /// Queues one event (already sanitized for this watcher). Never blocks. <paramref name="resyncState"/>
    /// describes where the page is now, for the marker a full queue is replaced with.
    /// </summary>
    public void Offer(JsonObject ev, Func<JsonObject> resyncState)
    {
        lock (_gate)
        {
            if (_closed) return;
            var at = ev["at"] is JsonValue v && v.TryGetValue<long>(out var a) && a > 0 ? a : Now;
            var key = CoalesceKeyOf(ev);
            if (key is not null && _queue.Last?.Value is { } last && last.CoalesceKey == key)
            {
                last.Repeat++;
                return;
            }
            if (_queue.Count >= _capacity) PurgeLocked(resyncState(), "gap", 0);
            _queue.AddLast(new Line(ev, ++_seq, at, key));
        }
        _signal.Release();
    }

    /// <summary>
    /// Queues a <c>resync</c> marker: the source lost <paramref name="lost"/> events before they reached this
    /// daemon (<c>source</c>), or the window started over (<c>restarted</c>).
    /// </summary>
    public void OfferResync(string reason, long lost, JsonObject state)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_queue.Count >= _capacity) PurgeLocked(state, "gap", lost);
            else _queue.AddLast(new Line(Resync(state, reason, lost), ++_seq, Now, null));
        }
        _signal.Release();
    }

    /// <summary>Under the gate: empties the queue and puts a resync marker in its place.</summary>
    private void PurgeLocked(JsonObject state, string reason, long extraLost)
    {
        var purged = 0L;
        // An unsent resync in the queue hands its count on: every event dropped is counted exactly once.
        foreach (var l in _queue)
            purged += (string?)l.Event["type"] == "resync" ? (long?)l.Event["lost"] ?? 0 : l.Repeat;
        // The discarded lines keep their numbers (never reused), so the jump in seq up to the resync shows
        // the gap; lost counts the events in it (a folded line is several, an earlier marker its own count).
        _queue.Clear();
        _queue.AddLast(new Line(Resync(state, reason, purged + extraLost), ++_seq, Now, null));
    }

    private static JsonObject Resync(JsonObject state, string reason, long lost)
    {
        var o = new JsonObject { ["type"] = "resync", ["reason"] = reason };
        if (lost > 0) o["lost"] = lost;
        foreach (var (k, val) in state) o[k] = val?.DeepClone();
        return o;
    }

    /// <summary>
    /// The last line: <c>closed</c> with <paramref name="reason"/>. It always fits (a full queue is emptied
    /// for it, with a resync first). What is queued is still written, then the writer ends.
    /// </summary>
    public void Close(string reason, JsonObject state)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_queue.Count >= _capacity) PurgeLocked(state, "gap", 0);
            _queue.AddLast(new Line(new JsonObject { ["type"] = "closed", ["reason"] = reason }, ++_seq, Now, null));
            _closed = true;
        }
        _signal.Release();
    }

    /// <summary>Stops at once, dropping what is queued (unwatch, or the client went away).</summary>
    public void Abort()
    {
        lock (_gate)
        {
            _closed = true;
            _aborted = true;
            _queue.Clear();
        }
        _signal.Release();
    }

    internal string Serialize(JsonObject ev, long seq, long at, int repeat)
    {
        var line = new JsonObject { ["type"] = ev["type"]?.DeepClone(), ["seq"] = seq, ["at"] = at };
        foreach (var (k, val) in ev)
            if (k is not ("type" or "at" or "repeat")) line[k] = val?.DeepClone();
        if (repeat > 1) line["repeat"] = repeat;
        var text = JsonRpcProtocol.SerializeNotification("browser.watchEvent", new { watchId = Id, @event = line });
        // A page can show a terminal's process token like any other text; it never leaves the daemon.
        return ProcessTokens.AnyLive ? ProcessTokens.Redact(text) : text;
    }

    private async Task DrainAsync()
    {
        try
        {
            while (true)
            {
                await _signal.WaitAsync().ConfigureAwait(false);
                while (true)
                {
                    Line? next;
                    int repeat;
                    lock (_gate)
                    {
                        if (_aborted) return;
                        next = _queue.First?.Value;
                        if (next is null)
                        {
                            if (_closed) return;
                            break;
                        }
                        _queue.RemoveFirst();
                        // Read under the gate: an offer may still have been folding into it.
                        repeat = next.Repeat;
                    }
                    await _write(Serialize(next.Event, next.Seq, next.At, repeat)).ConfigureAwait(false);
                    Interlocked.Increment(ref _written);
                    if ((string?)next.Event["type"] == "closed") return;
                }
            }
        }
        catch (Exception ex)
        {
            // The client went away mid-write; its cleanup removes the registration.
            lock (_gate) { _closed = true; _queue.Clear(); }
            ServerLog.Log($"browser.watch {Id}: writer stopped: {ex.GetType().Name}");
        }
        finally
        {
            _finished.TrySetResult();
        }
    }
}

/// <summary>
/// Every watcher on this daemon of ONE panel in ONE window, and that panel's last known place (address,
/// title, load state) for resync markers. Only the window that holds the panel may feed it.
/// </summary>
internal sealed class BrowserPanelHub(string windowClientId, string panelId)
{
    public string WindowClientId { get; } = windowClientId;
    public string PanelId { get; } = panelId;
    public List<BrowserWatcher> Watchers { get; } = new();
    public string Url { get; set; } = "";
    public string? Title { get; set; }
    public string LoadState { get; set; } = "complete";
    public ITimer? Renew { get; set; }
    public bool Ended { get; set; }

    /// <summary>Whether any watcher asked for bodies: the window is asked to capture them only then.</summary>
    public bool AnyBodies => Watchers.Any(w => w.Bodies);

    /// <summary>Where the page is now, as a resync marker and the <c>start</c> line say it.</summary>
    public JsonObject State()
    {
        var o = new JsonObject { ["url"] = Url, ["loadState"] = LoadState };
        if (Title is not null) o["title"] = Title;
        return o;
    }

    /// <summary>A navigation or load event moves the panel's place.</summary>
    public void Learn(JsonObject ev)
    {
        switch ((string?)ev["type"])
        {
            case "nav":
                if ((string?)ev["url"] is { } u) Url = u;
                if ((string?)ev["title"] is { } t) Title = t;
                if ((string?)ev["kind"] is "load" or "leave") LoadState = "loading";
                break;
            case "load":
                if ((string?)ev["url"] is { Length: > 0 } lu) Url = lu;
                if ((string?)ev["title"] is { } lt) Title = lt;
                if ((string?)ev["state"] is { } s) LoadState = s;
                break;
        }
    }
}
