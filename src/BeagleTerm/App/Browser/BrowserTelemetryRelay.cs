using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Browser;

/// <summary>
/// The GUI backend's part of browser panel telemetry (docs/features/browser-watch.md): which daemons
/// asked to watch which panels, and the relay of what the page collected to them. A daemon's
/// <c>browser.watch</c> reaches this window as <c>window.call {domain:"browser", cmd:"watch"}</c> on that
/// daemon's bridge; this asks the page to report the panel (<c>browser:command watch</c>), records a
/// <b>lease</b> for that bridge, and from then on forwards the page's <c>browser:telemetry</c> batches to it
/// as <c>browser.telemetry</c>.
///
/// <para>
/// Every event is sanitized here (<see cref="BrowserTelemetry.Sanitize"/>) before it leaves this machine,
/// with bodies and headers only for a lease that asked for them: a daemon may be on another host.
/// </para>
///
/// <para>
/// Bounded at every step. A lease lives <c>leaseMs</c> unless renewed (the daemon renews well inside it),
/// so a daemon that went away without a word stops costing anything. Each lease has one send in flight
/// and a capped backlog behind it; what does not fit is counted and reported to the daemon as
/// <c>dropped</c>, which its watchers see as a <c>resync</c>. A page whose panel no lease covers is told to
/// stop reporting.
/// </para>
/// </summary>
internal sealed class BrowserTelemetryRelay
{
    internal const int MaxLeases = 64;
    internal const int MaxBacklog = 1000;
    internal const int MaxBatch = 200;
    internal const int MinLeaseMs = 5_000;
    internal const int MaxLeaseMs = 300_000;
    internal const int DefaultLeaseMs = 60_000;

    private sealed class Lease(ISessionBridge bridge, string panelId)
    {
        public ISessionBridge Bridge { get; } = bridge;
        public string PanelId { get; } = panelId;
        public bool Bodies { get; set; }
        public DateTimeOffset Expires { get; set; }
        public List<JsonObject> Backlog { get; } = new();
        public long Dropped { get; set; }
        public bool Sending { get; set; }
        public bool Closing { get; set; }
    }

    private readonly WindowHub _windows;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly List<Lease> _leases = new();

    public BrowserTelemetryRelay(WindowHub windows, TimeProvider? time = null)
    {
        _windows = windows;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Leases held (tests and diagnostics).</summary>
    internal int LeaseCount { get { lock (_gate) return _leases.Count; } }

    private static string? Str(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// <c>watch {panelId?, bodies?, leaseMs?}</c> from a daemon: the page starts (or keeps) reporting the
    /// panel and answers where it is; the result says <c>watching: false</c> when this bridge held no
    /// lease on it a moment ago, so the daemon knows anything in between was lost.
    /// </summary>
    public async Task<WindowHub.Answer> WatchAsync(ISessionBridge from, JsonElement? args, TimeSpan? timeout, CancellationToken ct)
    {
        var panelId = Str(args, "panelId");
        var bodies = args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("bodies", out var b) && b.ValueKind == JsonValueKind.True;
        var leaseMs = args is { ValueKind: JsonValueKind.Object } a2 && a2.TryGetProperty("leaseMs", out var l) && l.TryGetDouble(out var lm)
            ? (int)Math.Clamp(lm, MinLeaseMs, MaxLeaseMs) : DefaultLeaseMs;
        lock (_gate)
        {
            if (_leases.Count >= MaxLeases && !_leases.Any(x => ReferenceEquals(x.Bridge, from) && x.PanelId == panelId))
                return new WindowHub.Answer(false, null, "busy", null);
        }

        JsonElement page;
        try
        {
            page = await _windows.BrowserCommandAsync("watch", panelId, JsonSerializer.SerializeToElement(new { bodies }),
                WindowHub.Bound(timeout), ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { return new WindowHub.Answer(false, null, "timeout", null); }
        catch (ControlCommandException ex) { return new WindowHub.Answer(false, null, WindowCallContract.ReasonOrFailed(ex.Reason), null); }
        if (!Ok(page, out var result, out var failure)) return failure!;
        var resolved = Str(result, "panelId");
        if (string.IsNullOrEmpty(resolved)) return new WindowHub.Answer(false, null, "failed", "The page did not name the panel");

        bool wasWatching;
        lock (_gate)
        {
            var lease = _leases.FirstOrDefault(x => ReferenceEquals(x.Bridge, from) && x.PanelId == resolved && !x.Closing);
            wasWatching = lease is not null && lease.Expires > _time.GetUtcNow();
            if (lease is null) _leases.Add(lease = new Lease(from, resolved));
            lease.Bodies = bodies;
            lease.Expires = _time.GetUtcNow().AddMilliseconds(leaseMs);
        }
        var answer = JsonNode.Parse(result!.Value.GetRawText())!.AsObject();
        // The page says whether IT was reporting; what the daemon needs is whether THIS daemon was hearing it.
        answer["watching"] = wasWatching && (answer["watching"]?.GetValue<bool>() ?? true);
        return new WindowHub.Answer(true, JsonSerializer.SerializeToElement(answer), null, null);
    }

    /// <summary><c>unwatch {panelId}</c> from a daemon: its lease goes, and the page stops when no lease is left.</summary>
    public async Task<WindowHub.Answer> UnwatchAsync(ISessionBridge from, JsonElement? args, TimeSpan? timeout, CancellationToken ct)
    {
        var panelId = Str(args, "panelId");
        bool last;
        lock (_gate)
        {
            _leases.RemoveAll(x => ReferenceEquals(x.Bridge, from) && x.PanelId == panelId);
            last = panelId is not null && !_leases.Any(x => x.PanelId == panelId);
        }
        if (last) await StopPageAsync(panelId!, timeout, ct).ConfigureAwait(false);
        return new WindowHub.Answer(true, JsonSerializer.SerializeToElement(new { unwatched = true }), null, null);
    }

    private async Task StopPageAsync(string panelId, TimeSpan? timeout, CancellationToken ct)
    {
        try
        {
            await _windows.BrowserCommandAsync("unwatch", panelId, null, WindowHub.Bound(timeout), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or ControlCommandException or OperationCanceledException)
        {
            // The page is gone or busy; it stops on its own when its panel closes.
        }
    }

    private static bool Ok(JsonElement page, out JsonElement? result, out WindowHub.Answer? failure)
    {
        result = null;
        failure = null;
        if (page.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            result = page.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object ? r.Clone() : null;
            if (result is null) failure = new WindowHub.Answer(false, null, "failed", null);
            return result is not null;
        }
        var error = page.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        // The store's own words for a panel that does not exist (browser-panels.svelte.ts).
        failure = error is not null && (error.StartsWith("No browser panel", StringComparison.Ordinal))
            ? new WindowHub.Answer(false, null, "not-found", null)
            : new WindowHub.Answer(false, null, "failed", WindowCallContract.ScrubDetail("failed", error));
        return false;
    }

    /// <summary>
    /// <c>browser:telemetry {panelId, events, dropped?}</c> from the page: each lease on the panel gets the
    /// events, sanitized for it, queued behind its one send in flight.
    /// </summary>
    public void OnTelemetry(JsonElement payload)
    {
        var panelId = Str(payload, "panelId");
        if (string.IsNullOrEmpty(panelId)) return;
        var dropped = payload.TryGetProperty("dropped", out var d) && d.TryGetInt64(out var dv) && dv > 0 ? dv : 0;
        var events = payload.TryGetProperty("events", out var ev) && ev.ValueKind == JsonValueKind.Array ? ev : default;

        List<Lease> kick = [];
        List<string> unwatched = [];
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var gone in _leases.Where(x => x.Expires <= now && !x.Sending).ToList())
            {
                _leases.Remove(gone);
                if (!_leases.Any(x => x.PanelId == gone.PanelId)) unwatched.Add(gone.PanelId);
            }
            var leases = _leases.Where(x => x.PanelId == panelId && !x.Closing && x.Expires > now).ToList();
            if (leases.Count == 0 && !unwatched.Contains(panelId)) unwatched.Add(panelId);
            foreach (var lease in leases)
            {
                lease.Dropped = lease.Dropped + dropped;
                if (events.ValueKind == JsonValueKind.Array)
                {
                    foreach (var raw in events.EnumerateArray())
                    {
                        if (BrowserTelemetry.Sanitize(raw, lease.Bodies) is not { } clean) continue;
                        if ((string?)clean["type"] == "closed") lease.Closing = true;
                        if (lease.Backlog.Count >= MaxBacklog && !lease.Closing) { lease.Dropped++; continue; }
                        lease.Backlog.Add(clean);
                        if (lease.Closing) break;
                    }
                }
                if (!lease.Sending && (lease.Backlog.Count > 0 || lease.Dropped > 0))
                {
                    lease.Sending = true;
                    kick.Add(lease);
                }
            }
        }
        foreach (var lease in kick) _ = Task.Run(() => SendAsync(lease));
        foreach (var p in unwatched) _ = StopPageAsync(p, null, CancellationToken.None);
    }

    /// <summary>One send in flight per lease: the next batch waits for the daemon's answer.</summary>
    private async Task SendAsync(Lease lease)
    {
        while (true)
        {
            JsonObject[] batch;
            long dropped;
            lock (_gate)
            {
                if (lease.Backlog.Count == 0 && lease.Dropped == 0)
                {
                    lease.Sending = false;
                    if (lease.Closing) _leases.Remove(lease);
                    return;
                }
                var n = Math.Min(MaxBatch, lease.Backlog.Count);
                batch = lease.Backlog.GetRange(0, n).ToArray();
                lease.Backlog.RemoveRange(0, n);
                dropped = lease.Dropped;
                lease.Dropped = 0;
            }
            bool keep;
            try
            {
                var reply = await lease.Bridge.SendRequestAsync("browser.telemetry", new
                {
                    panelId = lease.PanelId,
                    events = new JsonArray(batch.Cast<JsonNode>().ToArray()),
                    dropped,
                }).ConfigureAwait(false);
                // watched:false — nobody on that daemon watches it any more (or it never knew this lease).
                keep = !reply.IsError && !(reply.Result is { ValueKind: JsonValueKind.Object } r
                    && r.TryGetProperty("watched", out var w) && w.ValueKind == JsonValueKind.False);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[BrowserTelemetryRelay] browser.telemetry not delivered: {ex.GetType().Name}");
                keep = false;
            }
            if (!keep)
            {
                bool last;
                lock (_gate)
                {
                    _leases.Remove(lease);
                    lease.Sending = false;
                    last = !_leases.Any(x => x.PanelId == lease.PanelId);
                }
                if (last) await StopPageAsync(lease.PanelId, null, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
    }
}
