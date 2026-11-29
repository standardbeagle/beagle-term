using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App.Handlers;
using BeagleTerm.Terminal;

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
/// from every host's daemon too.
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

    /// <summary>One browser-panel command; the page's whole <c>browser:result</c>.</summary>
    internal Task<JsonElement> BrowserCommandAsync(string cmd, string? panelId, JsonElement? args, TimeSpan timeout,
        CancellationToken ct) =>
        RoundTripAsync("browser:command", correlationId => new { correlationId, panelId, cmd, args }, timeout, ct);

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
                var page = await BrowserCommandAsync(cmd, panelId, args, budget, ct).ConfigureAwait(false);
                if (IsOk(page)) return new Answer(true, ResultOf(page), null, null);
                // The page's own message, scrubbed to a detail; never a message of its own.
                var error = page.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                return new Answer(false, null, "failed", WindowCallContract.ScrubDetail("failed", error));
            }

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
