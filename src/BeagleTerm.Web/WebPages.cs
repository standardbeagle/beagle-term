using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.App;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web;

/// <summary>A page of a dev server: the port that was pressed, on the computer of the terminal it was pressed in.</summary>
/// <param name="Host">The computer's connection key; null is the web host's own.</param>
/// <param name="Computer">Its name, as the phone shows it.</param>
/// <param name="Path">Where the page starts: path and query, as the link had them.</param>
internal sealed record PageTarget(string? Host, string Computer, int Port, string Path);

/// <summary>How the web host reaches a page's port: a local port, and what has to be let go of afterwards.</summary>
/// <param name="Forwarded">A forward to another computer listens there; otherwise the dev server itself.</param>
/// <param name="Alive">False once the forward is gone: its port may be somebody else's by then.</param>
internal sealed record PageRoute(int LocalPort, bool Forwarded, Func<bool> Alive, Action Release);

/// <summary>What <see cref="WebPages.Open"/> answers: the page and its ticket, or why not.</summary>
internal readonly record struct OpenedPage(string? Id, string? Ticket, string? Error = null);

/// <summary>
/// The dev server page a paired phone has open: one per web host, and a new one closes the one before
/// (docs/design/web-client/DESIGN.md, "Localhost pages"; tests/Statewalk/models/checked/phone-page.kdl).
/// <para>The app opens a port and gets a ticket (<see cref="Open"/>). The page's own address swaps it, once, for a cookie of its own
/// (<see cref="Redeem"/>), and every request there finds the page by that cookie (<see cref="Find"/>).</para>
/// <para>It is the page of one sign-in of one device with Full terminal, and that is looked up for every request. Whatever ends the
/// page also ends what is on its way and lets the forward go (<see cref="Close(Page)"/>).</para>
/// </summary>
internal sealed class WebPages : IDisposable
{
    public const string CookieName = "__Host-bt_page";

    internal static readonly TimeSpan TicketFor = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan LongestLife = TimeSpan.FromHours(8);
    internal static readonly TimeSpan ConnectPatience = TimeSpan.FromSeconds(10);
    private const int MaxPathChars = 2048;

    internal enum Phase { Opening, Waiting, Open, Closed }

    internal sealed class Page
    {
        private readonly CancellationTokenSource _stop = new();

        internal Page(DeviceSession session, PageTarget target, DateTimeOffset now)
        {
            (DeviceId, SessionId, Target, Created, Used, Ended) = (session.DeviceId, session.SessionId, target, now, now, _stop.Token);
        }

        public string Id { get; } = "pg_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        public PageTarget Target { get; }
        /// <summary>Cancelled when the page closes, and with it everything on its way.</summary>
        public CancellationToken Ended { get; }
        /// <summary>To the dev server, and nowhere else: whatever address is asked for, it connects to the page's port.</summary>
        public HttpMessageInvoker Server => _server ?? throw new OperationCanceledException("The page is closed.");

        internal readonly string DeviceId, SessionId;
        internal readonly DateTimeOffset Created;
        internal DateTimeOffset Used;
        internal byte[]? TicketHash, CookieHash;
        internal PageRoute? Route;
        internal HttpMessageInvoker? _server;
        internal Phase Phase = Phase.Opening;

        internal void Stop()
        {
            try { _stop.Cancel(); }
            catch (AggregateException ex) { DiagnosticLog.Log($"[WebPages] while closing: {ex.InnerException?.GetType().Name}"); }
        }
    }

    private readonly WebAuth _auth;
    private readonly Func<PageTarget, PageRoute?> _route;
    private readonly Func<PageTarget, bool> _refused;
    private readonly object _lock = new();
    private Page? _page;
    private (string? Host, int Port)? _shownLast;
    private (byte[] CookieHash, PageTarget Target)? _closedLast;
    private bool _disposed;

    /// <param name="route">Reaches a port, starting a forward where the computer is another one. Null: it cannot be reached.</param>
    /// <param name="refused">Ports no page is opened from: BeagleTerm's own.</param>
    public WebPages(WebAuth auth, Func<PageTarget, PageRoute?> route, Func<PageTarget, bool> refused)
    {
        (_auth, _route, _refused) = (auth, route, refused);
        auth.Pages = this;
    }

    /// <summary>A path that can stand in a Location header behind the page's address, and nothing else.</summary>
    internal static bool IsPath(string path) =>
        path.Length is > 0 and <= MaxPathChars && path[0] == '/' && path.All(c => c is > ' ' and < '\u007f' and not '\\');

    /// <summary>Opens a port for the sign-in that asked. The page before it closes, whoever had it.</summary>
    public OpenedPage Open(DeviceSession session, PageTarget target)
    {
        if (target.Port is < 1 or > 65535 || !IsPath(target.Path)) return new(null, null, "bad-request");
        if (_refused(target)) return new(null, null, "port");
        var page = new Page(session, target, _auth.Time.GetUtcNow());
        Page? before;
        lock (_lock)
        {
            if (_disposed) return new(null, null, "closed");
            (before, _page) = (_page, page);
        }
        if (before is not null) Close(before);

        PageRoute? route = null;
        try
        {
            // Listed before this look at the table: access taken away from here on finds the page (Cut).
            if (!Allowed(page))
            {
                Close(page);
                return new(null, null, "scope");
            }
            route = _route(target);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticLog.Log($"[WebPages] no way to the port: {ex.GetType().Name}");
        }
        if (route is null)
        {
            Close(page);
            return new(null, null, "unreachable");
        }

        var ticket = WebDownloads.Random(32);
        bool given;
        lock (_lock)
        {
            given = page.Phase is Phase.Opening;
            if (given)
            {
                (page.Route, page._server) = (route, ServerOf(route));
                (page.TicketHash, page.Used, page.Phase) = (WebDownloads.Hash(ticket), _auth.Time.GetUtcNow(), Phase.Waiting);
            }
        }
        if (given) return new(page.Id, ticket);
        // Closed while the port was being reached: nobody else knows of this forward.
        Release(route);
        return new(null, null, "closed");
    }

    /// <summary>The ticket, once: the page's cookie, where it starts, and whether another dev server had this address before.</summary>
    public (string Cookie, string Path, bool Changed)? Redeem(string ticket)
    {
        Sweep();
        var cookie = WebDownloads.Random(32);
        lock (_lock)
        {
            if (_page is not { Phase: Phase.Waiting, TicketHash: { } hash } page
                || !CryptographicOperations.FixedTimeEquals(hash, WebDownloads.Hash(ticket))) return null;
            (page.TicketHash, page.CookieHash, page.Phase, page.Used) = (null, WebDownloads.Hash(cookie), Phase.Open, _auth.Time.GetUtcNow());
            var shown = (page.Target.Host, page.Target.Port);
            var changed = _shownLast != shown;
            _shownLast = shown;
            return (cookie, page.Target.Path, changed);
        }
    }

    /// <summary>The open page a cookie stands for, if its phone may still have it; a request found it, so it is in use.</summary>
    public Page? Find(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie) || cookie.Length > 128) return null;
        Sweep();
        lock (_lock)
        {
            if (_page is not { Phase: Phase.Open, CookieHash: { } hash } page
                || !CryptographicOperations.FixedTimeEquals(hash, WebDownloads.Hash(cookie))) return null;
            page.Used = _auth.Time.GetUtcNow();
            return page;
        }
    }

    /// <summary>What the closed page of this cookie was, to say which one it is that is closed.</summary>
    public PageTarget? Closed(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie) || cookie.Length > 128) return null;
        lock (_lock)
            return _closedLast is { } c && CryptographicOperations.FixedTimeEquals(c.CookieHash, WebDownloads.Hash(cookie)) ? c.Target : null;
    }

    /// <summary>Bytes of an answer or an upload moved: the page is in use.</summary>
    public void Touch(Page page)
    {
        lock (_lock) page.Used = _auth.Time.GetUtcNow();
    }

    /// <summary>"Close" on the phone. A device closes its own page only.</summary>
    public void Close(string deviceId, string? id) => CloseIf(p => p.DeviceId == deviceId && p.Id == id);

    /// <summary>The device's access ended: removed, or without Full terminal.</summary>
    public void Cut(string deviceId) => CloseIf(p => p.DeviceId == deviceId);

    /// <summary>One sign-in ended.</summary>
    public void CutSession(string sessionId) => CloseIf(p => p.SessionId == sessionId);

    /// <summary>Closes the page when its time is over, its phone may no longer have it, or its forward is gone.</summary>
    public void Sweep()
    {
        Page? page;
        lock (_lock) page = _page;
        if (page is not null && (Over(page) || !Allowed(page))) Close(page);
    }

    private bool Over(Page page)
    {
        var now = _auth.Time.GetUtcNow();
        lock (_lock)
            return now - page.Created >= LongestLife
                || (page.Phase is Phase.Waiting && now - page.Used >= TicketFor)
                || (page.Phase is Phase.Open && now - page.Used >= IdleFor)
                || page.Route is { } route && !route.Alive();
    }

    private bool Allowed(Page page) =>
        _auth.Sessions.IsLive(page.SessionId)
        && _auth.Store.GetWebDevice(page.DeviceId) is { IsActive: true } device && device.Scopes.Contains(DeviceGate.Terminal);

    private void CloseIf(Func<Page, bool> match)
    {
        Page? page;
        lock (_lock) page = _page is { } p && match(p) ? p : null;
        if (page is not null) Close(page);
    }

    /// <summary>The one end of a page, whatever the reason: nothing of it goes on, and its forward is let go of, once.</summary>
    private void Close(Page page)
    {
        PageRoute? route;
        HttpMessageInvoker? server;
        lock (_lock)
        {
            if (page.Phase is Phase.Closed) return;
            page.Phase = Phase.Closed;
            if (ReferenceEquals(_page, page)) _page = null;
            if (page.CookieHash is { } cookie) _closedLast = (cookie, page.Target);
            (route, server, page.Route, page._server) = (page.Route, page._server, null, null);
        }
        page.Stop();
        server?.Dispose();
        if (route is not null) Release(route);
    }

    private static void Release(PageRoute route)
    {
        try { route.Release(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { DiagnosticLog.Log($"[WebPages] forward not let go: {ex.GetType().Name}"); }
    }

    private static HttpMessageInvoker ServerOf(PageRoute route) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null,
        ConnectTimeout = ConnectPatience,
        RequestHeaderEncodingSelector = (_, _) => Encoding.Latin1,
        ResponseHeaderEncodingSelector = (_, _) => Encoding.Latin1,
        ConnectCallback = (_, ct) => ConnectAsync(route, ct),
    });

    private static async ValueTask<Stream> ConnectAsync(PageRoute route, CancellationToken ct)
    {
        Socket socket;
        try { socket = await DialAsync(IPAddress.Loopback, route.LocalPort, ct).ConfigureAwait(false); }
        // Node listens for "localhost" on ::1 alone where that name means it first. A forward listens on 127.0.0.1.
        catch (SocketException) when (!route.Forwarded)
        {
            socket = await DialAsync(IPAddress.IPv6Loopback, route.LocalPort, ct).ConfigureAwait(false);
        }
        // Looked at after connecting: if the forward still stands now, it was the forward that answered.
        if (route.Alive()) return new NetworkStream(socket, ownsSocket: true);
        socket.Dispose();
        throw new IOException("The forward is gone.");
    }

    private static async Task<Socket> DialAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        CloseIf(_ => true);
    }
}
