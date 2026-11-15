using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Browser;

/// <summary>
/// The backend half of the browser panels. The panels live in the window (a frame the window can talk
/// to), so this owns the two things the window cannot: a loopback proxy per target origin, and the
/// round trip that lets a caller outside the window — the control socket, so the CLI and the MCP
/// server — command a panel and read the answer.
///
/// A command is a request to the page and a reply from it. <see cref="CallAsync"/> sends
/// <c>browser:command</c> with a fresh correlation id and waits for the page's <c>browser:result</c>
/// carrying that id. A reply that names no pending call is dropped (never matched on null).
/// With no window to answer, the call fails after its deadline with a message that says so; a
/// panel that is merely slow is covered by the caller choosing the deadline (wait_for passes its own).
/// </summary>
internal sealed class BrowserHub : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    private readonly MessageSender _sender;
    private readonly Func<Uri, BrowserProxy> _startProxy;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Dictionary<string, BrowserProxy> _proxies = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _proxyLock = new();
    private bool _disposed;

    public BrowserHub(MessageSender sender, Func<Uri, BrowserProxy>? startProxy = null)
    {
        _sender = sender;
        _startProxy = startProxy ?? (uri => BrowserProxy.Start(uri));
    }

    /// <summary>Number of calls waiting on the window. For tests and diagnostics.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>
    /// Sends one command to the window and returns the page's result.
    /// </summary>
    public async Task<JsonElement> CallAsync(string cmd, string? panelId, JsonElement? args,
        TimeSpan? timeout, CancellationToken ct)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[correlationId] = tcs;
        try
        {
            _sender.Send("browser:command", new { correlationId, panelId, cmd, args });
            return await tcs.Task.WaitAsync(timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ControlCommandException(
                "No BeagleTerm window answered the browser command. Is a window open, and is the panel still showing?");
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    /// <summary>The window's answer to <c>browser:command</c> (<c>browser:result</c>).</summary>
    public void Complete(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (string.IsNullOrEmpty(ids.CorrelationId) || !_pending.TryGetValue(ids.CorrelationId, out var tcs))
            return;

        var ok = payload.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        if (ok)
        {
            tcs.TrySetResult(payload.TryGetProperty("result", out var r) ? r.Clone() : default);
        }
        else
        {
            var error = payload.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                ? e.GetString() : null;
            tcs.TrySetException(new ControlCommandException(string.IsNullOrWhiteSpace(error) ? "The page reported an error" : error));
        }
    }

    /// <summary>
    /// The proxy for <paramref name="url"/>'s origin, started on first use. Returns where the iframe
    /// should point for that URL and the real URL it stands for. One proxy per origin, shared by every
    /// panel, as one browser profile would.
    /// </summary>
    public (string ProxyUrl, string TargetUrl, string Origin) Resolve(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !BrowserProxy.IsProxyable(uri))
            throw new ControlCommandException("Only http and https addresses can be shown in a browser panel");

        var origin = uri.GetLeftPart(UriPartial.Authority);
        BrowserProxy proxy;
        BrowserProxy? evicted = null;
        lock (_proxyLock)
        {
            if (_disposed) throw new ControlCommandException("BeagleTerm is shutting down");
            if (!_proxies.TryGetValue(origin, out proxy!))
            {
                if (_proxies.Count >= MaxProxies) evicted = EvictLeastRecentlyUsed();
                _proxies[origin] = proxy = _startProxy(uri);
            }
            _lastUsed[origin] = ++_useClock;
        }
        evicted?.Dispose();
        return (proxy.ToProxyUrl(uri), uri.ToString(), origin);
    }

    /// <summary>
    /// The most origins proxied at once. A proxy is a loopback listener plus its accept loop, and
    /// one was started for every origin a panel (or the CLI, or the MCP tools) ever opened and none
    /// was stopped until the window closed — browsing through a few dozen sites left as many
    /// listeners. Past the cap the origin used least recently is stopped; a panel still showing it
    /// gets a fresh proxy the next time it navigates there.
    /// </summary>
    internal const int MaxProxies = 32;

    private readonly Dictionary<string, long> _lastUsed = new(StringComparer.OrdinalIgnoreCase);
    private long _useClock;

    /// <summary>Origins with a running proxy (tests and diagnostics).</summary>
    public int ProxyCount
    {
        get { lock (_proxyLock) return _proxies.Count; }
    }

    private BrowserProxy? EvictLeastRecentlyUsed()
    {
        string? oldest = null;
        var oldestUse = long.MaxValue;
        foreach (var (origin, used) in _lastUsed)
        {
            if (used < oldestUse) { oldest = origin; oldestUse = used; }
        }
        if (oldest is null) return null;
        _lastUsed.Remove(oldest);
        return _proxies.Remove(oldest, out var victim) ? victim : null;
    }

    public void Dispose()
    {
        lock (_proxyLock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var p in _proxies.Values) p.Dispose();
            _proxies.Clear();
            _lastUsed.Clear();
        }
        foreach (var tcs in _pending.Values)
            tcs.TrySetException(new ControlCommandException("BeagleTerm is shutting down"));
    }
}
