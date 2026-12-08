using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App.Handlers;
using BeagleTerm.Notifications;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// The GUI backend's one request/response round trip to the page, for callers outside the page that
/// need the window to DO something and say what happened: a daemon's <c>window.call</c> (relayed by
/// <see cref="DaemonDesktopBackend"/>), the control socket's <c>window</c> and <c>browser</c> methods.
///
/// <para>
/// A round trip sends a message carrying a fresh correlation id and waits — bounded — for the page's
/// answer carrying that id (<see cref="Complete"/>). An answer that names no pending call is dropped,
/// never matched on null. Pending calls are capped (<c>busy</c>); a deadline is <c>timeout</c>; a
/// shutdown fails every call still waiting.
/// </para>
///
/// <para>
/// <see cref="CallAsync"/> is the window.call vocabulary (<see cref="WindowCallContract"/>): a domain,
/// a verb, its arguments, the caller's process id and the host the request came from, sent as
/// <c>window:call</c> and answered by <c>window:callResult</c> (<c>window:command</c> is a different, older message). The <c>browser</c> domain is the
/// existing browser-panel path (<c>browser:command</c> / <c>browser:result</c>), so browser verbs work
/// from every host's daemon too. The <c>window</c> domain is the window ITSELF, answered here in the
/// backend: <c>screenshot</c> captures this window (only this window — <see cref="IWindowCapturer"/>)
/// as a PNG for diagnosing what the user sees.
/// </para>
/// </summary>
internal sealed class WindowHub : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(120);
    internal const int MaxPending = 64;

    /// <summary>What the window answered; <see cref="Reason"/> is from <see cref="WindowCallContract.Reasons"/>.</summary>
    internal sealed record Answer(bool Ok, JsonElement? Result, string? Reason, string? Detail);

    private readonly MessageSender _sender;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public WindowHub(MessageSender sender) => _sender = sender;

    /// <summary>
    /// Resolves a typed desktop reference (<c>args.desktop</c>) to one desktop id, or says why not
    /// (<c>not-found</c> / <c>ambiguous</c>), by the one rule over every host this window reaches
    /// (<see cref="DaemonDesktopBackend.ResolveDesktopRefAsync"/>). Set by the router; null in tests,
    /// where the reference is passed through as typed.
    /// </summary>
    public Func<string, CancellationToken, Task<(string? Id, string? Reason)>>? ResolveDesktop { get; set; }

    /// <summary>
    /// Captures this window for <c>window screenshot</c>. Set by the host on Windows; null elsewhere
    /// (and in tests that do not inject a fake), where the verb answers <c>unsupported</c>.
    /// </summary>
    public IWindowCapturer? Capturer { get; set; }

    /// <summary>How long a desktop switch gets to paint before the capture (tests set zero).</summary>
    internal TimeSpan DesktopSettle { get; set; } = TimeSpan.FromMilliseconds(300);

    internal const int DefaultShotWidth = 1600;
    internal const int MinShotWidth = 200;
    internal const int MaxShotWidth = 4096;
    /// <summary>
    /// The PNG's base64 cap. Under the daemon's 8 MB cap on a window's answer
    /// (<c>WindowCallRpcHandler.MaxResultBytes</c>), which would otherwise turn a big picture into a
    /// bare <c>failed</c>; the image is downscaled until it fits.
    /// </summary>
    internal const int MaxShotBase64Chars = 7 * 1024 * 1024;

    /// <summary>Calls waiting on the page (tests and diagnostics).</summary>
    public int PendingCount => _pending.Count;

    /// <summary>
    /// Sends <paramref name="type"/> with the payload <paramref name="payloadFor"/> builds for a fresh
    /// correlation id and returns the page's whole answer. Throws <see cref="TimeoutException"/> at the
    /// deadline, <see cref="ControlCommandException"/> when busy or shutting down.
    /// </summary>
    internal async Task<JsonElement> RoundTripAsync(string type, Func<string, object> payloadFor, TimeSpan timeout,
        CancellationToken ct)
    {
        if (_disposed) throw new ControlCommandException("BeagleTerm is shutting down", "window-gone");
        if (_pending.Count >= MaxPending)
            throw new ControlCommandException(WindowCallContract.Reasons["busy"], "busy");
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[correlationId] = tcs;
        try
        {
            _sender.Send(type, payloadFor(correlationId));
            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    /// <summary>The page's answer to a round trip (<c>window:callResult</c>, <c>browser:result</c>).</summary>
    public void Complete(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (string.IsNullOrEmpty(ids.CorrelationId) || !_pending.TryGetValue(ids.CorrelationId, out var tcs)) return;
        tcs.TrySetResult(payload.Clone());
    }

    /// <summary>
    /// One browser-panel command; the page's whole <c>browser:result</c>. <paramref name="callerProcessId"/>
    /// is the daemon process the request's token proved (null from the control socket): the page opens
    /// a panel on that terminal's desktop and forwards a localhost port of its host first, exactly as it
    /// does for <c>process:urlRequested</c>.
    /// </summary>
    internal Task<JsonElement> BrowserCommandAsync(string cmd, string? panelId, JsonElement? args, TimeSpan timeout,
        CancellationToken ct, string? callerProcessId = null) =>
        RoundTripAsync("browser:command", correlationId => new { correlationId, panelId, cmd, args, callerProcessId }, timeout, ct);

    internal static TimeSpan Bound(TimeSpan? timeout) =>
        timeout is { } t && t > TimeSpan.Zero ? (t > MaxTimeout ? MaxTimeout : t) : DefaultTimeout;

    /// <summary>
    /// One window.call: <c>window:call {correlationId, domain, cmd, args, callerProcessId, host}</c>
    /// answered by <c>window:callResult {correlationId, ok, result?, reason?, detail?}</c>; the
    /// <c>browser</c> domain goes the browser-panel way. Never throws for a window failure — the
    /// answer says which; only cancellation propagates.
    /// </summary>
    public async Task<Answer> CallAsync(string domain, string cmd, JsonElement? args, string? callerProcessId,
        string? host, TimeSpan? timeout, CancellationToken ct)
    {
        var budget = Bound(timeout);
        try
        {
            if (domain == "browser")
            {
                var panelId = args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("panelId", out var p)
                    && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                var page = await BrowserCommandAsync(cmd, panelId, args, budget, ct, callerProcessId).ConfigureAwait(false);
                if (IsOk(page)) return new Answer(true, ResultOf(page), null, null);
                // The page's own message, scrubbed to a detail; never a message of its own.
                var error = page.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                return new Answer(false, null, "failed", WindowCallContract.ScrubDetail("failed", error));
            }

            if (domain == "window")
                return await WindowAsync(cmd, args, callerProcessId, host, budget, ct).ConfigureAwait(false);

            // A typed desktop reference is resolved HERE, once, for every entry point (a daemon's
            // window.call and the control socket's window method): the page acts on desktopId and
            // never re-implements the rule over its own tabs.
            if (ResolveDesktop is { } resolve && args is { ValueKind: JsonValueKind.Object } typed
                && typed.TryGetProperty("desktop", out var dr) && dr.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(dr.GetString()) && !typed.TryGetProperty("desktopId", out _))
            {
                var (id, why) = await resolve(dr.GetString()!, ct).ConfigureAwait(false);
                if (id is null) return new Answer(false, null, WindowCallContract.ReasonOrFailed(why ?? "not-found"), null);
                var obj = JsonNode.Parse(typed.GetRawText())!.AsObject();
                obj["desktopId"] = id;
                args = JsonSerializer.SerializeToElement(obj);
            }

            var answer = await RoundTripAsync("window:call", correlationId => new
            {
                correlationId, domain, cmd, args, callerProcessId, host,
            }, budget, ct).ConfigureAwait(false);
            if (IsOk(answer)) return new Answer(true, ResultOf(answer), null, null);
            var said = answer.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var reason = WindowCallContract.ReasonOrFailed(said);
            // A detail rides only with a reason the page actually chose from the set.
            var detail = said == reason && answer.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString() : null;
            return new Answer(false, null, reason, WindowCallContract.ScrubDetail(reason, detail));
        }
        catch (TimeoutException)
        {
            return new Answer(false, null, "timeout", null);
        }
        catch (ControlCommandException ex)
        {
            return new Answer(false, null, WindowCallContract.ReasonOrFailed(ex.Reason), null);
        }
    }

    // -- The window itself --------------------------------------------------------------------------

    /// <summary>
    /// <c>window screenshot {maxWidth?, desktop?}</c> → <c>{png, width, height, bytes, desktop?}</c>:
    /// the window as a base64 PNG, at most <c>maxWidth</c> wide (default 1600, clamped 200–4096) and
    /// within <see cref="MaxShotBase64Chars"/>. With <c>desktop</c> the window shows that desktop for
    /// the capture and then goes back to the one it showed. Every capture is logged (who, how big —
    /// never the pixels) and told to the user as a toast.
    /// </summary>
    private async Task<Answer> WindowAsync(string cmd, JsonElement? args, string? callerProcessId, string? host,
        TimeSpan budget, CancellationToken ct)
    {
        if (cmd != "screenshot" || Capturer is not { } capturer) return new Answer(false, null, "unsupported", null);

        var maxWidth = DefaultShotWidth;
        string? desktopRef = null;
        if (args is { ValueKind: JsonValueKind.Object } a)
        {
            if (a.TryGetProperty("maxWidth", out var mw) && mw.ValueKind != JsonValueKind.Null)
            {
                if (mw.ValueKind != JsonValueKind.Number || !mw.TryGetDouble(out var n) || double.IsNaN(n))
                    return new Answer(false, null, "invalid", "maxWidth must be a number");
                maxWidth = (int)Math.Clamp(n, MinShotWidth, MaxShotWidth);
            }
            if (a.TryGetProperty("desktop", out var d) && d.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.GetString()))
                desktopRef = d.GetString();
        }

        string? desktopId = null, previous = null;
        if (desktopRef is not null)
        {
            if (ResolveDesktop is { } resolve)
            {
                var (id, why) = await resolve(desktopRef, ct).ConfigureAwait(false);
                if (id is null) return new Answer(false, null, WindowCallContract.ReasonOrFailed(why ?? "not-found"), null);
                desktopId = id;
            }
            else desktopId = desktopRef;

            // The page switches tabs, by the overlays' own rule: only while the window has focus.
            var shown = await ShowDesktopAsync(desktopId, callerProcessId, host, budget, ct).ConfigureAwait(false);
            if (!IsOk(shown))
            {
                var said = shown.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                return new Answer(false, null, WindowCallContract.ReasonOrFailed(said), null);
            }
            if (ResultOf(shown) is not { ValueKind: JsonValueKind.Object } res
                || !res.TryGetProperty("shown", out var switched) || switched.ValueKind != JsonValueKind.True)
                return new Answer(false, null, "failed",
                    "The window is not focused, so it did not switch to that desktop; focus it or omit desktop");
            previous = res.TryGetProperty("previous", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (DesktopSettle > TimeSpan.Zero) await Task.Delay(DesktopSettle, ct).ConfigureAwait(false);
        }

        PngImage image;
        try
        {
            image = await capturer.CaptureAsync(ct).WaitAsync(budget, ct).ConfigureAwait(false);
        }
        catch (WindowCaptureException ex)
        {
            return new Answer(false, null, "failed", WindowCallContract.ScrubDetail("failed", ex.Message));
        }
        finally
        {
            if (previous is not null && previous != desktopId)
            {
                try { await ShowDesktopAsync(previous, callerProcessId, host, budget, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is TimeoutException or ControlCommandException)
                {
                    DiagnosticLog.Log($"[WindowHub] could not switch back after a screenshot: {ex.GetType().Name}");
                }
            }
        }

        var (png, width, height) = EncodeBounded(image, maxWidth);
        if (png is null) return new Answer(false, null, "failed", "The screenshot is too large to send");

        var who = callerProcessId is null ? null : $"terminal {callerProcessId}";
        var where = string.IsNullOrEmpty(host) || host == "local" ? "this computer" : host;
        // Who asked and how big — never the image.
        DiagnosticLog.Log($"[WindowHub] screenshot {width}x{height} ({png.Length} bytes PNG, captured {image.Width}x{image.Height})"
            + $" taken by {who ?? "a caller with no terminal"} on {where}{(desktopId is null ? "" : $", desktop {desktopId}")}");
        try
        {
            _sender.Send("notification:new", new Notification
            {
                Id = Guid.NewGuid().ToString("N"),
                SourceId = callerProcessId ?? "window",
                Source = NotificationSource.PtySession,
                Severity = NotificationSeverity.Info,
                Demand = NotificationDemand.Outcome,
                GroupKey = "window-screenshot",
                // One entry per caller, however many it takes: a capture loop was 17 drawer rows.
                DedupeKey = $"window-screenshot:{callerProcessId ?? "window"}",
                Title = "Screenshot taken",
                Message = who is null ? $"Screenshot taken from {where}" : $"Screenshot taken by {who} on {where}",
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WindowHub] screenshot toast not sent: {ex.GetType().Name}");
        }

        return new Answer(true, JsonSerializer.SerializeToElement(new
        {
            png = Convert.ToBase64String(png), width, height, bytes = png.Length, desktop = desktopId,
        }), null, null);
    }

    /// <summary>The page's <c>window show {desktopId}</c>: <c>{shown, previous}</c>.</summary>
    private Task<JsonElement> ShowDesktopAsync(string desktopId, string? callerProcessId, string? host, TimeSpan budget,
        CancellationToken ct) =>
        RoundTripAsync("window:call", correlationId => new
        {
            correlationId, domain = "window", cmd = "show", args = new { desktopId }, callerProcessId, host,
        }, budget, ct);

    /// <summary>
    /// The image as a PNG no wider than <paramref name="maxWidth"/> whose base64 fits
    /// <paramref name="maxBase64Chars"/>, shrinking further (by 0.7 a step, down to
    /// <see cref="MinShotWidth"/>) until it does. Null when even that does not fit.
    /// </summary>
    internal static (byte[]? Png, int Width, int Height) EncodeBounded(PngImage image, int maxWidth,
        int maxBase64Chars = MaxShotBase64Chars)
    {
        var width = Math.Min(maxWidth, image.Width);
        while (true)
        {
            var scaled = image.DownscaleToWidth(width);
            var png = scaled.EncodePng();
            if ((png.Length + 2L) / 3 * 4 <= maxBase64Chars) return (png, scaled.Width, scaled.Height);
            if (width <= MinShotWidth) return (null, 0, 0);
            width = Math.Max(MinShotWidth, (int)(width * 0.7));
        }
    }

    private static bool IsOk(JsonElement answer) =>
        answer.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

    private static JsonElement? ResultOf(JsonElement answer) =>
        answer.TryGetProperty("result", out var r) ? r.Clone() : null;

    public void Dispose()
    {
        _disposed = true;
        foreach (var tcs in _pending.Values)
            tcs.TrySetException(new ControlCommandException("BeagleTerm is shutting down", "window-gone"));
    }
}
