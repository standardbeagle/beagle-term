using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using BeagleTerm.App;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace BeagleTerm.Web;

/// <summary>
/// The addresses dev servers' pages have on a paired phone: a listener of its own on 127.0.0.1, which <c>tailscale serve</c> gives ports
/// of its own (docs/design/web-client/DESIGN.md, "Localhost pages"). They are told apart by the exact Host, so each page has an origin of
/// its own: never the app's, and never another page's.
/// <para><b>Who gets in:</b> the browser that swapped a ticket for the page's cookie, for as long as <see cref="WebPages"/> finds the
/// page by it. Everything else gets a page that says it is closed, and no server is contacted.</para>
/// <para><b>Cookies ignore ports</b>, so the app's sign-in cookie arrives here. It and the page's own are taken out of every request, and
/// a dev server's answer cannot set either (<see cref="IsOurs"/>). So do those of other programs: only the page's own are passed on
/// (<see cref="PageCookies"/>).</para>
/// <para><b>Told and shown:</b> the dev server is told <c>localhost:port</c>, as on the computer; a redirect to that address leads to
/// this one. What is in a page is not rewritten. Bodies go through one buffer each and have no size limit.</para>
/// </summary>
internal sealed class WebPageRelay : IAsyncDisposable
{
    public const string TicketPath = "/.beagleterm/open/";
    private const string OwnPaths = "/.beagleterm/";

    /// <summary>Of one page, so that it leaves the others theirs.</summary>
    internal const int MaxConnections = 64, MaxSockets = 16;
    /// <summary>Of all pages together.</summary>
    internal const int MaxConnectionsInAll = 4 * MaxConnections, MaxSocketsInAll = 4 * MaxSockets;
    private const int PieceBytes = 64 * 1024;

    /// <summary>From the end of a request to the first byte of its answer. A first build is slow.</summary>
    internal static readonly TimeSpan FirstByte = TimeSpan.FromMinutes(2);
    /// <summary>No byte of an upload or an answer moving.</summary>
    internal static readonly TimeSpan Silence = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ClosingFor = TimeSpan.FromSeconds(5);

    /// <summary>Between two connections, not between two ends (RFC 9110, 7.6.1), and what <c>tailscale serve</c> adds about the user.</summary>
    private static readonly HashSet<string> NotPassedOn = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding",
        "Upgrade", "Host", "Expect", "Forwarded", "X-Real-IP",
    };

    /// <summary>Of an answer: these are about the whole computer, the app's address included, or name another one.</summary>
    private static readonly HashSet<string> NotAnswered = new(StringComparer.OrdinalIgnoreCase)
    {
        "Clear-Site-Data", "Strict-Transport-Security", "Alt-Svc",
    };

    private readonly WebPages _pages;
    private readonly TimeProvider _time;
    private readonly int _wantedPort;
    /// <summary>The origins by the Host a browser sends for each.</summary>
    private readonly Dictionary<string, string> _origins;
    private readonly string[] _addresses;
    private readonly Func<string, bool>? _isShared;
    private WebApplication? _app;
    private int _connections, _sockets;

    /// <param name="hosts">The names these addresses have, <c>name:port</c>, exactly as the browser sends Host; pages get them in this order.</param>
    /// <param name="isShared">Whether a phone reaches one of them now; a page gets no other. Null when all are.</param>
    public WebPageRelay(WebPages pages, int port, IReadOnlyList<string> hosts, TimeProvider? time = null, Func<string, bool>? isShared = null)
    {
        _isShared = isShared;
        var names = hosts.Select(h => h.Trim().ToLowerInvariant()).ToArray();
        if (names.Length == 0 || names.FirstOrDefault(n => !WebRequestPolicy.IsValidHostEntry(n)) is not null)
            throw new ArgumentException($"Not host names: {string.Join(", ", names)}", nameof(hosts));
        _addresses = names.Select(n => "https://" + n).ToArray();
        _origins = names.ToDictionary(n => n, n => "https://" + n, StringComparer.OrdinalIgnoreCase);
        (_pages, _wantedPort, _time) = (pages, port, time ?? TimeProvider.System);
    }

    /// <summary>A page's address is one of its own, or its page would be the app's.</summary>
    /// <exception cref="ArgumentException">It is no <c>name:port</c>, or the app has it.</exception>
    public static void CheckHost(string host, IEnumerable<string> appHosts)
    {
        var name = host.Trim().ToLowerInvariant();
        if (!WebRequestPolicy.IsValidHostEntry(name) || !name.Contains(':')) throw new ArgumentException($"--pages-host is not name:port: {host}");
        if (appHosts.Any(a => a.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"--pages-host is the app's own address: {host}");
    }

    public int Port { get; private set; }

    /// <summary>Requests not over yet. One is over a little after its answer has arrived: its timers go last.</summary>
    internal int Running => Volatile.Read(ref _connections);

    public async Task StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateSlimBuilder(WebHost.BuilderOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Listen(IPAddress.Loopback, _wantedPort, listen => listen.Protocols = HttpProtocols.Http1);
            // A little above our own, so the next one is told in words (503) and not only cut off.
            kestrel.Limits.MaxConcurrentConnections = MaxConnectionsInAll + 16;
            kestrel.Limits.MaxConcurrentUpgradedConnections = MaxSocketsInAll + 4;
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Limits.MaxRequestHeadersTotalSize = CookieJar.MaxHeaderBytes;
            kestrel.Limits.MaxRequestLineSize = 64 * 1024;
            kestrel.Limits.MaxRequestHeaderCount = 200;
            // Slow is allowed; standing still is not (Silence).
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;
            kestrel.RequestHeaderEncodingSelector = _ => Encoding.Latin1;
            kestrel.ResponseHeaderEncodingSelector = _ => Encoding.Latin1;
        });
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(HandleAsync);
        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        Port = addresses.Select(a => Uri.TryCreate(a, UriKind.Absolute, out var u) ? u.Port : 0).FirstOrDefault(p => p > 0);
        if (_isShared is { } shared) _pages.IsShared = address => shared(address["https://".Length..]);
        _pages.Addresses = _addresses;
    }

    private async Task HandleAsync(HttpContext context)
    {
        try
        {
            if (Interlocked.Increment(ref _connections) <= MaxConnectionsInAll) await DecideAsync(context).ConfigureAwait(false);
            else await SayTooManyAsync(context, null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever went wrong between the two ends: the phone's connection is cut, and never left as if the answer were whole.
            if (ex is not (OperationCanceledException or IOException or HttpRequestException or WebSocketException))
                DiagnosticLog.Log($"[WebPageRelay] {ex.GetType().Name}");
            context.Abort();
        }
        finally { Interlocked.Decrement(ref _connections); }
    }

    private static Task SayTooManyAsync(HttpContext context, PageTarget? page) =>
        SayAsync(context, 503, "Too many connections", "This page has too many connections open. Try again in a moment.", page);

    private async Task DecideAsync(HttpContext context)
    {
        var request = context.Request;
        var upgrade = context.WebSockets.IsWebSocketRequest;
        if (request.Host.Value is not { } host || !_origins.TryGetValue(host, out var address))
        {
            await SayAsync(context, 400, "Bad host", "This is not the address of a page.", null).ConfigureAwait(false);
            return;
        }
        // Another port of this name is the same site, the other pages' too, and what they ask comes with the cookie: only the page itself, or a tab, may.
        // A sign-in elsewhere may lead back to any path here, so no path is excepted.
        var origin = request.Headers.Origin;
        if (!WebRequestPolicy.CallerAllowed(request.Method, "/", upgrade, request.Headers["Sec-Fetch-Site"], request.Headers["Sec-Fetch-Mode"],
                request.Headers["Sec-Fetch-Dest"])
            || (origin.Count > 0 ? !string.Equals(origin.ToString(), address, StringComparison.OrdinalIgnoreCase) : upgrade))
        {
            await SayAsync(context, 403, "Not allowed", "Another page asked for this one.", null).ConfigureAwait(false);
            return;
        }
        // The next dev server has this address too. A worker of this one would answer for it, and see its ticket.
        if (request.Headers.ContainsKey("Service-Worker"))
        {
            await SayAsync(context, 403, "Not allowed", "A page opened on this device cannot install a service worker.", null).ConfigureAwait(false);
            return;
        }
        // Before the ticket: it is still good when the page loads again.
        if (CookieJar.IsTooFull(request.Headers.Cookie))
        {
            await CookieJar.EmptyAsync(context).ConfigureAwait(false);
            return;
        }
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        if (target.Length == 0 || target[0] != '/' || request.Method is "CONNECT" or "TRACE")
        {
            await SayAsync(context, 400, "Bad request", "This is not a request for a page.", null).ConfigureAwait(false);
            return;
        }
        if (target.StartsWith(OwnPaths, StringComparison.OrdinalIgnoreCase))
        {
            await SwapTicketAsync(context, address, target).ConfigureAwait(false);
            return;
        }
        var cookie = OwnCookie(request.Headers.Cookie, WebPages.CookieFor(address));
        if (_pages.Find(address, cookie) is not { } page)
        {
            await SayAsync(context, 403, "This page is closed", "Open it again from BeagleTerm.", _pages.Closed(cookie)).ConfigureAwait(false);
            return;
        }
        _pages.Shows(page);
        try
        {
            if (Interlocked.Increment(ref page.Connections) > MaxConnections) await SayTooManyAsync(context, page.Target).ConfigureAwait(false);
            else if (upgrade) await RelaySocketAsync(context, page, target).ConfigureAwait(false);
            else await RelayAsync(context, page, target).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref page.Connections); }
    }

    private async Task SwapTicketAsync(HttpContext context, string address, string target)
    {
        var ticket = target.StartsWith(TicketPath, StringComparison.Ordinal) ? target[TicketPath.Length..] : "";
        if (!HttpMethods.IsGet(context.Request.Method) || ticket.Length != WebDownloads.LinkChars || _pages.Redeem(address, ticket) is not { } opened)
        {
            await SayAsync(context, 403, "This link was used already", "It works once, and for a minute. Open the page again from BeagleTerm.", null).ConfigureAwait(false);
            return;
        }
        var headers = context.Response.Headers;
        // Lax, not Strict: a sign-in elsewhere that leads back here is a navigation from another site. The caller check does the rest.
        headers.SetCookie = $"{WebPages.CookieFor(address)}={opened.Cookie}; Path=/; Max-Age={(int)WebPages.LongestLife.TotalSeconds}; HttpOnly; Secure; SameSite=Lax";
        // Another dev server had this address, or it is not known which: what its page stored, its workers, cached files and cookies are not this one's. Never
        // "cookies", which would take the app's sign-in along, and those of every other program and computer of the tailnet.
        if (TakeCookies(opened.Page, context.Request) is { } expiries)
        {
            headers["Clear-Site-Data"] = "\"cache\", \"storage\"";
            headers.SetCookie = new StringValues([.. headers.SetCookie, .. expiries]);
        }
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.Location = address + opened.Page.Target.Path;
        context.Response.StatusCode = 302;
    }

    // --- Cookies ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Says whose the cookies are that the browser has as this page opens, and gives what expires those of the page this device had at this
    /// address before; null when that was the same server's, which keeps what it has. After a web host restart nothing is known of the
    /// cookies of the page before: what it left is taken for another program's.
    /// </summary>
    private string[]? TakeCookies(WebPages.Page page, HttpRequest request)
    {
        var before = _pages.TakeCookies(page, request.Headers.Cookie);
        // An earlier version uses the first address alone, and does not say so: after a restart another server's page may have been there since.
        var sure = before?.Cookies is not null || page.Address != _addresses[0];
        return sure && before?.Is(page.Target.Host, page.Target.Port) == true ? null
            : before?.Cookies?.Expiries(request.Host.Host, _pages.CookiesBeside(page)) ?? [];
    }

    /// <summary>The app's sign-in cookie and every page's own, in any spelling: no dev server gets or sets one.</summary>
    internal static bool IsOurs(ReadOnlySpan<char> cookie)
    {
        // "=name=value" is a cookie without a name, which some browsers send back as "name=value".
        cookie = cookie.TrimStart(" \t=");
        var equals = cookie.IndexOf('=');
        var name = (equals < 0 ? cookie : cookie[..equals]).Trim();
        return name.Equals(Auth.DeviceSessions.CookieName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(WebPages.CookieName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The page's own cookie by its exact name. Two of them are none.</summary>
    internal static string? OwnCookie(StringValues headers, string name)
    {
        string? found = null;
        foreach (var part in headers.SelectMany(h => (h ?? "").Split(';', StringSplitOptions.TrimEntries)))
        {
            if (!part.StartsWith(name + "=", StringComparison.Ordinal)) continue;
            if (found is not null) return null;
            found = part[(name.Length + 1)..];
        }
        return found;
    }

    // --- Requests -----------------------------------------------------------------------------------------------------------------

    private static Uri AddressOf(WebPages.Page page, string scheme, string target) => new($"{scheme}://localhost:{page.Target.Port}{target}",
        new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

    /// <summary>The headers the dev server gets, as if its page were open on the computer itself.</summary>
    private IEnumerable<(string Name, string Value)> HeadersFor(HttpRequest request, WebPages.Page page, string target)
    {
        var named = Named(request.Headers.Connection);
        foreach (var (name, values) in request.Headers)
        {
            if (NotPassedOn.Contains(name) || named.Contains(name) || name.StartsWith(':')
                || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Tailscale-", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
            {
                if (page.Cookies.Own(values, target, _pages.CookiesBeside(page)) is { } theirs) yield return (name, theirs);
                continue;
            }
            var ours = name.Equals("Origin", StringComparison.OrdinalIgnoreCase) || name.Equals("Referer", StringComparison.OrdinalIgnoreCase);
            foreach (var value in values)
                if (value is not null)
                    yield return (name, ours && IsAt(value, page.Address)
                        ? $"http://localhost:{page.Target.Port}{value[page.Address.Length..]}" : value);
        }
    }

    /// <summary>The address itself or something under it, and not one that only begins like it.</summary>
    private static bool IsAt(string url, string address) =>
        url.StartsWith(address, StringComparison.OrdinalIgnoreCase) && (url.Length == address.Length || url[address.Length] is '/' or '?' or '#');

    private static HashSet<string> Named(IEnumerable<string?> connection) =>
        new(connection.SelectMany(v => (v ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), StringComparer.OrdinalIgnoreCase);

    private async Task RelayAsync(HttpContext context, WebPages.Page page, string target)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, page.Ended);
        using var silence = new CancellationTokenSource(FirstByte, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, silence.Token);

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), AddressOf(page, "http", target))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            request.Content = new Upload(context.Request, () => { silence.CancelAfter(Silence); _pages.Touch(page); }, () => silence.CancelAfter(FirstByte));
        foreach (var (name, value) in HeadersFor(context.Request, page, target))
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content?.Headers.TryAddWithoutValidation(name, value);
        request.Headers.Host = $"localhost:{page.Target.Port}";

        HttpResponseMessage answer;
        try
        {
            answer = await page.Server.SendAsync(request, either.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !stop.IsCancellationRequested)
        {
            await SayAsync(context, silence.IsCancellationRequested ? 504 : 502, "The page does not answer",
                "Its server is not running, or is still starting. Load the page again in a moment.", page.Target).ConfigureAwait(false);
            return;
        }
        using (answer)
        {
            silence.CancelAfter(Silence);
            var response = context.Response;
            response.StatusCode = (int)answer.StatusCode;
            CopyAnswer(answer, response, page, target);
            // A stream of events stays open while nobody looks: it is no use of the page, as an open WebSocket is none.
            var events = answer.Content.Headers.ContentType?.MediaType == "text/event-stream";
            var buffer = ArrayPool<byte>.Shared.Rent(PieceBytes);
            try
            {
                var body = await answer.Content.ReadAsStreamAsync(either.Token).ConfigureAwait(false);
                // Sends the headers now; StartAsync would keep them until the first byte, which a stream of events may have only much later.
                await response.Body.FlushAsync(either.Token).ConfigureAwait(false);
                int n;
                while ((n = await body.ReadAsync(buffer, either.Token).ConfigureAwait(false)) > 0)
                {
                    await response.Body.WriteAsync(buffer.AsMemory(0, n), either.Token).ConfigureAwait(false);
                    silence.CancelAfter(Silence);
                    if (!events) _pages.Touch(page);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    private void CopyAnswer(HttpResponseMessage answer, HttpResponse response, WebPages.Page page, string target)
    {
        var named = Named(answer.Headers.Connection);
        foreach (var headers in new[] { answer.Headers.NonValidated, answer.Content.Headers.NonValidated })
            foreach (var (name, values) in headers)
            {
                if (NotPassedOn.Contains(name) || NotAnswered.Contains(name) || named.Contains(name)) continue;
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && response.StatusCode == 204) continue;
                var kept = values.AsEnumerable();
                if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) kept = kept.Where(c => !IsOurs(c.Split(';')[0])).Select(HereNotLocalhost)
                    .Where(c => page.Cookies.Sets(c, target, page.Ended));
                else if (name.Equals("Location", StringComparison.OrdinalIgnoreCase)) kept = kept.Select(l => Shown(l, page.Target.Port, page.Address));
                var copied = kept.ToArray();
                if (copied.Length > 0) response.Headers[name] = copied;
            }
    }

    /// <summary>A cookie for <c>localhost</c> by name is one for this address: without the name the browser takes it.</summary>
    internal static string HereNotLocalhost(string cookie) => string.Join(';', cookie.Split(';')
        .Where((part, i) => i == 0 || !part.Replace(" ", "").TrimEnd('.').Replace("=.", "=").Equals("domain=localhost", StringComparison.OrdinalIgnoreCase)));

    /// <summary>A redirect to the dev server's own address, as the phone reaches it. Any other stays as it is.</summary>
    internal static string Shown(string location, int port, string address)
    {
        if (!location.StartsWith("http", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(location, UriKind.Absolute, out var to)
            || to.Port != port || to.Host is not ("localhost" or "127.0.0.1" or "[::1]")) return location;
        var after = location.IndexOf("://", StringComparison.Ordinal) + 3;
        var rest = location.IndexOfAny(['/', '?', '#'], after);
        return rest < 0 ? address + "/" : address + (location[rest] == '/' ? "" : "/") + location[rest..];
    }

    /// <summary>The phone's body, one buffer at a time.</summary>
    private sealed class Upload(HttpRequest request, Action moved, Action sent) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, default);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(PieceBytes);
            try
            {
                moved();
                int n;
                while ((n = await request.Body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    moved();
                }
                sent();
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = request.ContentLength ?? 0;
            return request.ContentLength is not null;
        }
    }

    // --- WebSockets ---------------------------------------------------------------------------------------------------------------

    private async Task RelaySocketAsync(HttpContext context, WebPages.Page page, string target)
    {
        try
        {
            if (Interlocked.Increment(ref page.Sockets) > MaxSockets | Interlocked.Increment(ref _sockets) > MaxSocketsInAll)
            {
                await SayAsync(context, 503, "Too many connections", "This page has too many live connections open.", page.Target).ConfigureAwait(false);
                return;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, page.Ended);
            using var server = new ClientWebSocket();
            server.Options.CollectHttpResponseDetails = true;
            foreach (var (name, value) in HeadersFor(context.Request, page, target))
                if (!name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)) server.Options.SetRequestHeader(name, value);
            server.Options.SetRequestHeader("Host", $"localhost:{page.Target.Port}");
            foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols) server.Options.AddSubProtocol(protocol);
            using (var patience = new CancellationTokenSource(FirstByte, _time))
            using (var either = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, patience.Token))
            {
                try { await server.ConnectAsync(AddressOf(page, "ws", target), page.Server, either.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException && !stop.IsCancellationRequested)
                {
                    var status = (int)server.HttpStatusCode;
                    await SayAsync(context, status is >= 400 and < 600 ? status : 502, "The page does not answer", "Its server took no live connection.", page.Target).ConfigureAwait(false);
                    return;
                }
            }
            using var phone = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = server.SubProtocol,
                // A phone that vanished is noticed, and its place is free again.
                KeepAliveInterval = TimeSpan.FromSeconds(20),
                KeepAliveTimeout = TimeSpan.FromSeconds(40),
            }).ConfigureAwait(false);
            var up = PumpAsync(phone, server, stop.Token);
            var down = PumpAsync(server, phone, stop.Token);
            var first = await Task.WhenAny(up, down).ConfigureAwait(false);
            // One side is done. The other may answer the close; it is not waited for long.
            if (first.IsCompletedSuccessfully) stop.CancelAfter(ClosingFor);
            else await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref page.Sockets);
            Interlocked.Decrement(ref _sockets);
        }
    }

    private static async Task PumpAsync(WebSocket from, WebSocket to, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(PieceBytes);
        try
        {
            while (true)
            {
                var got = await from.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (got.MessageType == WebSocketMessageType.Close)
                {
                    var status = from.CloseStatus ?? WebSocketCloseStatus.Empty;
                    if (to.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        await to.CloseOutputAsync(status, status == WebSocketCloseStatus.Empty ? null : from.CloseStatusDescription, ct).ConfigureAwait(false);
                    return;
                }
                await to.SendAsync(buffer.AsMemory(0, got.Count), got.MessageType, got.EndOfMessage, ct).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // --- Our own words ------------------------------------------------------------------------------------------------------------

    /// <param name="loadAgain">Seconds until the browser loads the same address again; 0 is never.</param>
    internal static async Task SayAsync(HttpContext context, int status, string title, string text, PageTarget? page, int loadAgain = 0)
    {
        var again = loadAgain == 0 ? "" : $"<meta http-equiv=\"refresh\" content=\"{loadAgain}\">";
        var where = page is null ? "" : $"<p><b>localhost:{page.Port}</b> on {WebUtility.HtmlEncode(page.Computer)}</p>";
        var body = Encoding.UTF8.GetBytes($$"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">{{again}}
            <title>{{title}}</title><style>body{font:16px/1.5 system-ui;margin:3rem 1.5rem;color-scheme:light dark}</style>
            <h1>{{title}}</h1>{{where}}<p>{{text}}</p></html>
            """);
        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength = body.Length;
        response.Headers.CacheControl = "no-store";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        // What was sent along is not read.
        response.Headers.Connection = "close";
        if (!HttpMethods.IsHead(context.Request.Method)) await response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // First: the server waits for the requests that are still answering.
        _pages.Dispose();
        if (_app is not { } app) return;
        _app = null;
        try { await app.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { await app.DisposeAsync().ConfigureAwait(false); }
    }
}
