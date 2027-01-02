using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell.Network;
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

    private readonly Func<Uri, BrowserProxy> _startProxy;
    private readonly Dictionary<string, BrowserProxy> _proxies = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _proxyLock = new();
    /// <summary>
    /// Every port a proxy had. A page's origin is its proxy's port, so a second site on a port would find the first one's
    /// storage, and be taken for it by a panel that still shows the first.
    /// </summary>
    private readonly HashSet<int> _usedPorts = [];
    /// <summary>One store for all panels, so those on one site share its sign-in.</summary>
    private readonly SiteCookies _cookies = new();
    private bool _disposed;

    /// <param name="windows">
    /// The page round trip this shares with window.call; a hub of its own when omitted.
    /// </param>
    public BrowserHub(MessageSender sender, Func<Uri, BrowserProxy>? startProxy = null, WindowHub? windows = null)
    {
        Windows = windows ?? new WindowHub(sender);
        Telemetry = new BrowserTelemetryRelay(Windows);
        _startProxy = startProxy ?? (uri => BrowserProxy.Start(uri, null, UnusedPort, cookies: _cookies));
    }

    /// <summary>Which daemons watch which panels, and the relay of the page's telemetry to them.</summary>
    public BrowserTelemetryRelay Telemetry { get; }

    /// <summary>
    /// The request/response round trip to the page. <c>browser:command</c> is one of its uses; a
    /// daemon's <c>window.call</c> and the control socket's <c>window</c> are the others.
    /// </summary>
    public WindowHub Windows { get; }

    /// <summary>Number of calls waiting on the window. For tests and diagnostics.</summary>
    public int PendingCount => Windows.PendingCount;

    /// <summary>
    /// Sends one command to the window and returns the page's result.
    /// </summary>
    public async Task<JsonElement> CallAsync(string cmd, string? panelId, JsonElement? args,
        TimeSpan? timeout, CancellationToken ct)
    {
        JsonElement payload;
        try
        {
            payload = await Windows.BrowserCommandAsync(cmd, panelId, args, timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ControlCommandException(
                "No BeagleTerm window answered the browser command. Is a window open, and is the panel still showing?");
        }

        if (payload.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
            return payload.TryGetProperty("result", out var r) ? r.Clone() : default;
        var error = payload.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() : null;
        throw new ControlCommandException(string.IsNullOrWhiteSpace(error) ? "The page reported an error" : error);
    }

    /// <summary>The window's answer to <c>browser:command</c> (<c>browser:result</c>).</summary>
    public void Complete(JsonElement payload) => Windows.Complete(payload);

    /// <summary>
    /// The proxy for <paramref name="url"/>'s origin, started on first use. Returns where the iframe
    /// should point for that URL and the real URL it stands for. One proxy per origin, shared by every
    /// panel, as one browser profile would.
    /// </summary>
    /// <param name="windowOrigin">The origin of the window that shows it, as the window says it.</param>
    /// <param name="from">The address of the page that led here; null when the user or a command opened it.</param>
    public (string ProxyUrl, string TargetUrl, string Origin) Resolve(string url, string? windowOrigin = null, string? from = null)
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
            if (windowOrigin is not null) proxy.WindowOrigin = windowOrigin;
        }
        evicted?.Dispose();
        var ledBy = from is null || (Uri.TryCreate(from, UriKind.Absolute, out var page) && SiteCookies.SameSiteAs(page, uri))
            ? RequestFrom.Site : RequestFrom.AnotherSitesLink;
        return (proxy.Open(uri, ledBy), uri.ToString(), origin);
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

    /// <summary>A free port no proxy of this run had. Called under the lock.</summary>
    private int UnusedPort()
    {
        for (var tries = 0; tries < 200; tries++)
        {
            var port = LoopbackListener.FreePort();
            if (_usedPorts.Add(port)) return port;
        }
        throw new InvalidOperationException("no port is free that no site had");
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
        Windows.Dispose();
    }
}
