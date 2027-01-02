using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.PowerShell.Network;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Browser;

/// <summary>
/// A loopback reverse proxy bound to ONE target origin, serving a browser panel's iframe.
///
/// Why a proxy: a page shown in the panel has to be both frameable and drivable. Many dev servers and
/// most sites send <c>X-Frame-Options</c> / <c>frame-ancestors</c>, and a cross-origin frame cannot be
/// read or clicked from the window. Served from here, the page is a normal same-origin-to-itself
/// document: frame blocking is stripped, and <c>/__beagle/bridge.js</c> is injected so the panel can
/// post it commands (see bridge.js).
///
/// One listener per target origin keeps root-relative URLs (<c>/assets/app.js</c>) working with no body
/// rewriting, which is why it is not one path-prefixed proxy for everything. It relays WebSockets, so a
/// dev server's hot reload keeps working. Binding is loopback only, a request whose Host is not this
/// listener is refused (DNS rebinding), and the target is fixed at construction: this is never an open
/// relay. It checks its own connections (<see cref="LoopbackPeer"/>).
///
/// Content-Security-Policy is removed from the pages it serves, because a page policy would block the
/// injected script and the panel exists to drive the page. That is a trade made for developer pages the
/// user chose to open here; do not point the panel at a page whose CSP you are relying on.
///
/// Cookies never reach the web view, which would take every panel's page for one host: the site's go into
/// <see cref="SiteCookies"/>, its requests get theirs from there, and <c>/__beagle/cookies.js</c> gives a page its document.cookie.
/// </summary>
internal sealed class BrowserProxy : IDisposable
{
    public const string ControlPrefix = "/__beagle/";
    public const string BridgePath = "/__beagle/bridge.js";
    public const string GotoPath = "/__beagle/goto";
    public const string CookieScriptPath = "/__beagle/cookies.js";
    public const string CookiesPath = "/__beagle/cookies";

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Host",
        // The web view's own are not the site's: see SiteCookies.
        "Cookie", "Set-Cookie",
    };

    // Headers that stop a page being framed or let it run without the injected script. Content-Length
    // is not copied as a header: the listener frames the body itself (ContentLength64 or chunked), see
    // ProxyAsync. Content-Encoding goes because the client decodes what it decompressed.
    private static readonly HashSet<string> Stripped = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Frame-Options", "Content-Security-Policy", "Content-Security-Policy-Report-Only",
        "Content-Length", "Content-Encoding",
        // Nothing of a site is kept under its port, which another site can have in a later run: see RelayResponseAsync.
        "Cache-Control", "Expires", "Pragma", "ETag", "Last-Modified",
    };

    private static readonly Regex HeadOpen = new(@"<head(\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlOpen = new(@"<html(\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MetaCsp = new(
        @"<meta[^>]+http-equiv\s*=\s*[""']?content-security-policy[""']?[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // What forbids a page requests it waits for, in a Permissions-Policy or a Feature-Policy: cookies.js needs them.
    private static readonly Regex WaitingRequests = new(@"(?<=^|[,;])\s*sync-xhr\b[^,;]*[,;]?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Lazy<string> BridgeScript = new(() => Embedded("bridge.js"));
    private static readonly Lazy<string> CookieScript = new(() => Embedded("cookies.js"));

    private static string Embedded(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private readonly HttpListener _listener;
    private readonly HttpClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _targetOrigin;
    private readonly SiteCookies _cookies;
    private int _otherUserLogged, _unprovenLogged, _unreadableLogged;

    /// <summary>Whose process a client is, asked for every request.</summary>
    internal Func<IPEndPoint, IPEndPoint, LoopbackPeer.Owner> OwnerOf { get; }

    /// <summary>The origin this proxy serves, e.g. <c>http://localhost:5173</c>.</summary>
    public Uri Target { get; }

    public int Port { get; }

    /// <summary>Where the iframe points, e.g. <c>http://127.0.0.1:53412</c>.</summary>
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>The origin of the window whose panel shows this, which the bridge obeys (bridge.js); null gives no page a bridge.</summary>
    public string? WindowOrigin { get; set; }

    /// <summary>Whether BeagleTerm's own window shows it. Another browser's (development) may be on 127.0.0.1 itself and has cookies of others there.</summary>
    private bool IsInAppWindow => WindowOrigin is PackagedResourceServer.CustomSchemeOrigin or PackagedResourceServer.WindowsOrigin;

    private BrowserProxy(HttpListener listener, int port, Uri target, HttpMessageHandler? handler,
        Func<IPEndPoint, IPEndPoint, LoopbackPeer.Owner>? ownerOf, SiteCookies? cookies)
    {
        _cookies = cookies ?? new SiteCookies();
        _listener = listener;
        Port = port;
        OwnerOf = ownerOf ?? SystemsOwnerOf;
        Target = target;
        _targetOrigin = target.GetLeftPart(UriPartial.Authority);
        _client = new HttpClient(handler ?? CreateHandler(target), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan, // a page may hold a long poll; the iframe owns the deadline
        };
    }

    /// <summary>The system's own word.</summary>
    internal static LoopbackPeer.Owner SystemsOwnerOf(IPEndPoint client, IPEndPoint server) =>
        LoopbackPeer.Of(client, server, SockDiag.HolderOf);

    public static bool IsProxyable(Uri uri) => uri.IsAbsoluteUri && (uri.Scheme is "http" or "https");

    /// <summary>Starts a proxy for <paramref name="target"/>'s origin on a free loopback port.</summary>
    public static BrowserProxy Start(Uri target, HttpMessageHandler? handler = null) => Start(target, handler, LoopbackListener.FreePort);

    /// <summary><paramref name="choosePort"/> is asked again whenever the port it gave turns out to be taken.</summary>
    /// <param name="ownerOf">Whose process a client is; the kernel's word when omitted.</param>
    /// <param name="cookies">The store it shares with the other panels' proxies; one of its own when omitted.</param>
    internal static BrowserProxy Start(Uri target, HttpMessageHandler? handler, Func<int> choosePort,
        Func<IPEndPoint, IPEndPoint, LoopbackPeer.Owner>? ownerOf = null, SiteCookies? cookies = null)
    {
        if (!IsProxyable(target)) throw new ArgumentException("only http and https pages can be shown", nameof(target));
        var (listener, port) = LoopbackListener.StartOnFreePort(choosePort, "127.0.0.1");
        var proxy = new BrowserProxy(listener, port, target, handler, ownerOf, cookies);
        _ = Task.Run(() => proxy.AcceptLoopAsync(proxy._cts.Token));
        return proxy;
    }

    /// <summary>The URL in the proxy that shows <paramref name="url"/> (which must be on this origin).</summary>
    public string ToProxyUrl(Uri url) => BaseUrl + url.PathAndQuery + url.Fragment;

    private static HttpMessageHandler CreateHandler(Uri target)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            // Browsers write a cookie's other letters in UTF-8; without this such a request fails.
            RequestHeaderEncodingSelector = (name, _) => name == "Cookie" ? Encoding.UTF8 : null,
            ResponseHeaderEncodingSelector = (name, _) => name == "Set-Cookie" ? Encoding.UTF8 : null,
        };
        // A dev server on https://localhost uses a self-signed certificate. Trust that for loopback only.
        if (target.IsLoopback)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return handler;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { return; } // listener closed
            _ = Task.Run(() => HandleAsync(ctx, ct), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var owner = OwnerOf(ctx.Request.RemoteEndPoint, ctx.Request.LocalEndPoint);
            if (owner is not (LoopbackPeer.Owner.Ours or LoopbackPeer.Owner.NotChecked))
            {
                // Each said once: a page the user left closes its connections early, and that must not hide the other.
                if (owner == LoopbackPeer.Owner.AnotherUsers)
                {
                    if (Interlocked.Exchange(ref _otherUserLogged, 1) == 0)
                        DiagnosticLog.Log("[BrowserProxy] refused a connection: not this user's process");
                }
                else if (owner == LoopbackPeer.Owner.Unreadable)
                {
                    if (Interlocked.Exchange(ref _unreadableLogged, 1) == 0)
                        DiagnosticLog.Log("[BrowserProxy] refused a connection: the system's connection table could not be read");
                }
                else if (Interlocked.Exchange(ref _unprovenLogged, 1) == 0)
                    DiagnosticLog.Log("[BrowserProxy] refused a connection: the system's connection table does not name it");
                await RefuseAsync(ctx, 403, owner == LoopbackPeer.Owner.Unreadable
                    ? "BeagleTerm could not read this computer's connection table, so it did not load this page."
                    : "Not allowed");
                return;
            }

            var host = ctx.Request.Headers["Host"];
            if (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}")
            {
                await RefuseAsync(ctx, 421, "Misdirected request");
                return;
            }

            // A site's service worker would stay with the port in the web view's data, and serve whichever site has the port next.
            if (ctx.Request.Headers["Service-Worker"] is not null) { await RefuseAsync(ctx, 403, "Service workers do not run in a browser panel"); return; }

            if (IsInAppWindow)
            {
                // The window opens the panels, and it is no neighbour of theirs. What says it comes from one is another panel's page.
                if (ctx.Request.Headers["Sec-Fetch-Site"] == "same-site") { await RefuseAsync(ctx, 403, "Not allowed"); return; }
                // A panel's page is shown by the window and by its own site's pages, whatever frames are in between.
                ctx.Response.AppendHeader("Content-Security-Policy", "frame-ancestors 'self' " + WindowOrigin);
                // The web view is to hold no cookies for a panel.
                if (ctx.Request.Headers["Cookie"] is not null) ctx.Response.AppendHeader("Clear-Site-Data", "\"cookies\"");
            }

            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == BridgePath) { await WriteBridgeAsync(ctx); return; }
            if (path == CookieScriptPath) { await WriteScriptAsync(ctx, CookieScript.Value); return; }
            if (path == CookiesPath) { await AnswerPageAsync(ctx); return; }
            if (path == GotoPath) { await WriteGotoAsync(ctx); return; }
            if (path.StartsWith(ControlPrefix, StringComparison.Ordinal)) { await RefuseAsync(ctx, 404, "Not found"); return; }

            if (ctx.Request.IsWebSocketRequest) { await RelayWebSocketAsync(ctx, ct); return; }
            await ProxyAsync(ctx, ct);
        }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception)
        {
            // Never the exception text: it carries internals. The panel shows this line.
            try { await WriteTextAsync(ctx, 502, $"BeagleTerm could not reach {_targetOrigin}"); }
            catch
            {
                // The response could not be written (client gone, or already begun): never leave it open.
                try { ctx.Response.Abort(); } catch { /* already gone */ }
            }
        }
    }

    private async Task ProxyAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        using var outbound = new HttpRequestMessage(new HttpMethod(req.HttpMethod), _targetOrigin + req.Url!.PathAndQuery);

        if (req.HasEntityBody)
        {
            var content = new StreamContent(req.InputStream);
            if (req.ContentLength64 >= 0) content.Headers.ContentLength = req.ContentLength64;
            outbound.Content = content;
        }

        foreach (string name in req.Headers)
        {
            if (HopByHop.Contains(name) || name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = req.Headers[name]!;
            if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) value = value == BaseUrl ? _targetOrigin : value;
            else if (name.Equals("Referer", StringComparison.OrdinalIgnoreCase)) value = value.Replace(BaseUrl, _targetOrigin);
            if (!outbound.Headers.TryAddWithoutValidation(name, value))
                outbound.Content?.Headers.TryAddWithoutValidation(name, value);
        }

        var url = outbound.RequestUri!;
        var from = FromOf(req);
        if (_cookies.HeaderFor(url, from) is { } cookies) outbound.Headers.TryAddWithoutValidation("Cookie", cookies);

        using var inbound = await _client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (inbound.Headers.TryGetValues("Set-Cookie", out var set))
            foreach (var cookie in set) _cookies.Take(url, cookie, from);
        // The next address of an opening that is sent on is opened from where the first was.
        if (from != RequestFrom.AnotherSite && req.Headers["Sec-Fetch-Site"] != "same-origin" && inbound.Headers.Location is { } next
            && Uri.TryCreate(url, next, out var then) && then.GetLeftPart(UriPartial.Authority) == _targetOrigin)
            Open(then, from);
        var res = ctx.Response;
        try
        {
            await RelayResponseAsync(req, inbound, res, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The response has begun: its status and headers are the target's, and they may already
            // be on the wire, so no error page can follow. Abort the connection so the browser sees a
            // failed load. Left open, the browser waits on a body that will never end, on one of the
            // six connections Chromium allows per host, so later requests to the proxy queue behind it.
            try { res.Abort(); } catch { /* already gone */ }
        }
    }

    private async Task RelayResponseAsync(HttpListenerRequest req, HttpResponseMessage inbound,
        HttpListenerResponse res, CancellationToken ct)
    {
        res.StatusCode = (int)inbound.StatusCode;
        res.Headers["Cache-Control"] = "no-store";

        foreach (var h in inbound.Headers.Concat(inbound.Content.Headers))
        {
            if (HopByHop.Contains(h.Key) || Stripped.Contains(h.Key)) continue;
            foreach (var v in h.Value)
            {
                if (h.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)) res.RedirectLocation = RewriteLocation(v);
                else if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) res.ContentType = v;
                else if (h.Key.Equals("Clear-Site-Data", StringComparison.OrdinalIgnoreCase))
                {
                    // The site's cookies are here. Its storage is its port's, which the web view may clear.
                    if (v.Contains("\"cookies\"") || v.Contains("\"*\"")) _cookies.Clear(inbound.RequestMessage!.RequestUri!);
                    if (v.Contains("\"storage\"") || v.Contains("\"*\"")) res.AppendHeader(h.Key, "\"storage\"");
                }
                else if (h.Key.Equals("Permissions-Policy", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Feature-Policy", StringComparison.OrdinalIgnoreCase))
                {
                    if (WaitingRequests.Replace(v, "").Trim(' ', ',', ';') is { Length: > 0 } rest) res.AppendHeader(h.Key, rest);
                }
                else res.AppendHeader(h.Key, v);
            }
        }

        var isHtml = inbound.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml";
        await using var body = await inbound.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (isHtml)
        {
            var encoding = EncodingFor(inbound.Content.Headers.ContentType);
            using var reader = new StreamReader(body, encoding);
            var html = Inject(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
            var bytes = encoding.GetBytes(html);
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        else
        {
            if (BodyLength(req.HttpMethod, inbound) is { } length) res.ContentLength64 = length;
            else res.SendChunked = true;
            await body.CopyToAsync(res.OutputStream, ct).ConfigureAwait(false);
        }
        res.Close();
    }

    /// <summary>
    /// The length of the body as it will be relayed, or null when it is not known and the response
    /// must be chunked. The client decompresses (<see cref="DecompressionMethods.All"/>), and a body
    /// it decoded carries no Content-Length any more; a body that was not encoded keeps the target's.
    /// That matters most for media: a <c>&lt;video&gt;</c> needs the length (and a 206's framing) to
    /// know the resource's size and seek in it, and every non-HTML response used to go out chunked,
    /// even when nothing had been decompressed. A response that has no body (HEAD, 204, 304, 1xx) keeps
    /// the old framing.
    /// </summary>
    private static long? BodyLength(string method, HttpResponseMessage inbound)
    {
        var status = (int)inbound.StatusCode;
        if (method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || status < 200 || status is 204 or 304)
            return null;
        if (inbound.Content.Headers.ContentEncoding.Count > 0) return null; // still encoded: not the length relayed
        return inbound.Content.Headers.ContentLength;
    }

    /// <summary>Adds the cookies' script and the bridge to an HTML page and drops a meta-tag content security policy.</summary>
    internal static string Inject(string html)
    {
        html = MetaCsp.Replace(html, "");
        const string tag = "<script src=\"" + CookieScriptPath + "\"></script><script src=\"" + BridgePath + "\"></script>";
        var head = HeadOpen.Match(html);
        if (head.Success) return html.Insert(head.Index + head.Length, tag);
        var root = HtmlOpen.Match(html);
        if (root.Success) return html.Insert(root.Index + root.Length, tag);
        return tag + html;
    }

    private string RewriteLocation(string location)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var abs)) return location; // relative: stays on the proxy
        if (!IsProxyable(abs)) return location;
        if (abs.GetLeftPart(UriPartial.Authority).Equals(_targetOrigin, StringComparison.OrdinalIgnoreCase))
            return ToProxyUrl(abs);
        // Another origin: hand it to the panel, which opens a proxy for it.
        return BaseUrl + GotoPath + "?u=" + Uri.EscapeDataString(location);
    }

    // ---- where a request comes from --------------------------------------------------------------------------------------------
    // For the web view every panel's page is 127.0.0.1, so it cannot say which requests come from another site's page.

    /// <summary>
    /// The most openings remembered, for Back and for a panel that loads its page again. Past it the oldest counts as led there by
    /// another site's link, as does every address no panel opened.
    /// </summary>
    internal const int MaxOpened = 64;
    private readonly OrderedDictionary<string, RequestFrom> _opened = new(StringComparer.Ordinal); // the latest is last

    /// <summary>.NET leaves an apostrophe as it is, a browser escapes it in a query.</summary>
    private static string OpenedKey(string pathAndQuery) => pathAndQuery.Replace("'", "%27");

    /// <summary>The URL in the proxy at which a panel opens <paramref name="url"/>, remembering who led it there.</summary>
    public string Open(Uri url, RequestFrom from)
    {
        lock (_opened)
        {
            _opened.Remove(OpenedKey(url.PathAndQuery));
            _opened.Add(OpenedKey(url.PathAndQuery), from);
            if (_opened.Count > MaxOpened) _opened.RemoveAt(0);
        }
        return ToProxyUrl(url);
    }

    private RequestFrom FromOf(HttpListenerRequest req)
    {
        if (IsFromOwnPage(req) || req.Headers["Sec-Fetch-Site"] == "none") return RequestFrom.Site;
        if (req.IsWebSocketRequest || req.HttpMethod is not ("GET" or "HEAD") || req.Headers["Sec-Fetch-Mode"] is not (null or "navigate")
            || req.Headers["Origin"] is not null) // opening a page sends none
            return RequestFrom.AnotherSite;
        lock (_opened) return _opened.GetValueOrDefault(OpenedKey(req.RawUrl ?? "/"), RequestFrom.AnotherSitesLink);
    }

    /// <summary>Whether a page of this proxy sent it. No page can write these headers itself.</summary>
    private bool IsFromOwnPage(HttpListenerRequest req) =>
        req.Headers["Sec-Fetch-Site"] is { } site ? site == "same-origin"
        : req.Headers["Origin"] is { } origin ? origin == BaseUrl
        : req.Headers["Referer"]?.StartsWith(BaseUrl + "/", StringComparison.Ordinal) == true;

    /// <summary>document.cookie (cookies.js): takes what the page writes, if anything, and answers with what it reads.</summary>
    private async Task AnswerPageAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        if (req.HttpMethod != "POST" || !IsFromOwnPage(req)) { await RefuseAsync(ctx, 403, "Not allowed"); return; }
        if (req.ContentLength64 is < 0 or > MaxWrittenCookie || req.QueryString["path"] is not ['/', ..] path
            || !Uri.TryCreate(_targetOrigin + path, UriKind.Absolute, out var page))
        {
            await RefuseAsync(ctx, 400, "Bad request");
            return;
        }
        using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
        var written = await reader.ReadToEndAsync().ConfigureAwait(false);
        if (written.Length > 0) _cookies.TakeFromScript(page, written);
        ctx.Response.Headers["Cache-Control"] = "no-store";
        await WriteTextAsync(ctx, 200, _cookies.ForScript(page));
    }

    /// <summary>Well above the longest cookie a browser takes, attributes included.</summary>
    private const int MaxWrittenCookie = 16 * 1024;

    private static Encoding EncodingFor(MediaTypeHeaderValue? contentType)
    {
        try { if (contentType?.CharSet is { Length: > 0 } cs) return Encoding.GetEncoding(cs.Trim('"')); }
        catch (ArgumentException) { /* unknown charset: fall through */ }
        return Encoding.UTF8;
    }

    private async Task RelayWebSocketAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var protocols = (ctx.Request.Headers["Sec-WebSocket-Protocol"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        using var upstream = new ClientWebSocket();
        foreach (var p in protocols) upstream.Options.AddSubProtocol(p);
        var origin = ctx.Request.Headers["Origin"];
        upstream.Options.SetRequestHeader("Origin", origin is null || origin == BaseUrl ? _targetOrigin : origin);
        upstream.Options.CollectHttpResponseDetails = true;

        var url = new Uri(_targetOrigin + ctx.Request.Url!.PathAndQuery);
        var from = FromOf(ctx.Request);
        using var invoker = new HttpMessageInvoker(new WithCookies(_client, _cookies.HeaderFor(url, from)), disposeHandler: false);
        var wsUri = new UriBuilder(Target) { Scheme = Target.Scheme == "https" ? "wss" : "ws", Path = ctx.Request.Url!.AbsolutePath, Query = ctx.Request.Url.Query.TrimStart('?') }.Uri;
        try { await upstream.ConnectAsync(wsUri, invoker, ct).ConfigureAwait(false); }
        catch { await WriteTextAsync(ctx, 502, "WebSocket upstream unavailable"); return; }
        if (upstream.HttpResponseHeaders?.TryGetValue("Set-Cookie", out var set) == true)
            foreach (var cookie in set) _cookies.Take(url, cookie, from);

        var accepted = await ctx.AcceptWebSocketAsync(upstream.SubProtocol).ConfigureAwait(false);
        using var downstream = accepted.WebSocket;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pumps = new[]
        {
            Pump(downstream, upstream, linked.Token),
            Pump(upstream, downstream, linked.Token),
        };
        await Task.WhenAny(pumps).ConfigureAwait(false);
        linked.Cancel();
        try { await Task.WhenAll(pumps).ConfigureAwait(false); } catch { /* the other side ended */ }
    }

    /// <summary>Adds the cookies to a handshake: ClientWebSocket itself refuses some letters that a cookie may have.</summary>
    private sealed class WithCookies(HttpClient client, string? cookies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (cookies is not null) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
    }

    private static async Task Pump(WebSocket from, WebSocket to, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && from.State == WebSocketState.Open)
            {
                var r = await from.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    if (to.State == WebSocketState.Open)
                        await to.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                if (to.State != WebSocketState.Open) return;
                await to.SendAsync(buffer.AsMemory(0, r.Count), r.MessageType, r.EndOfMessage, ct).ConfigureAwait(false);
            }
        }
        catch (WebSocketException) { /* peer dropped */ }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private Task WriteBridgeAsync(HttpListenerContext ctx) =>
        WriteScriptAsync(ctx, BridgeScript.Value.Replace("'__BEAGLE_WINDOW_ORIGIN__'", JsonSerializer.Serialize(WindowOrigin)));

    private static async Task WriteScriptAsync(HttpListenerContext ctx, string script)
    {
        var bytes = Encoding.UTF8.GetBytes(script);
        ctx.Response.ContentType = "text/javascript; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    // The landing page for "this redirect / link leaves the proxied origin": tell the panel.
    private static async Task WriteGotoAsync(HttpListenerContext ctx)
    {
        const string page = "<!doctype html><meta charset=utf-8><title>Opening…</title>" +
            "<script>parent.postMessage({__bt:1,event:'navigate',url:new URLSearchParams(location.search).get('u')},'*')</script>";
        var bytes = Encoding.UTF8.GetBytes(page);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    /// <summary>Answers without reading the request's body, and ends the connection: kept alive, the listener would wait for
    /// the rest of that body on a pool thread.</summary>
    private static Task RefuseAsync(HttpListenerContext ctx, int status, string text)
    {
        ctx.Response.KeepAlive = false;
        return WriteTextAsync(ctx, status, text);
    }

    private static async Task WriteTextAsync(HttpListenerContext ctx, int status, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Close(); } catch { /* already closed */ }
        _client.Dispose();
        _cts.Dispose();
    }
}
