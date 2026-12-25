using System.Net;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web;

/// <summary>A page of a dev server: the port that was pressed, on the computer of the terminal it was pressed in.</summary>
/// <param name="Host">The computer's connection key; null is the web host's own.</param>
/// <param name="Computer">Its name, as the phone shows it.</param>
/// <param name="Path">Where the page starts: path and query, as the link had them.</param>
internal sealed record PageTarget(string? Host, string Computer, int Port, string Path);

/// <summary>What <see cref="WebPages.Open"/> answers: the page, its ticket and the computer it is on, or why not.</summary>
/// <param name="Closed">Another dev server's page that this device had open until now, and that closed for this one.</param>
internal readonly record struct OpenedPage(string? Id, string? Ticket, string? Error = null, string? Computer = null, PageTarget? Closed = null);

/// <summary>
/// The dev server page a paired phone has open: one per web host, and a new one closes the one before
/// (docs/design/web-client/DESIGN.md, "Localhost pages"; tests/Statewalk/models/checked/phone-page.kdl).
/// <para>The app opens a port and gets a ticket (<see cref="Open"/>). The page's own address swaps it, once, for a cookie of its own
/// (<see cref="Redeem"/>), and every request there finds the page by that cookie (<see cref="Find"/>).</para>
/// <para>It is the page of one sign-in of one device with Full terminal, and that is looked up for every request. Whatever ends the
/// page also ends what is on its way (<see cref="Close(Page)"/>).</para>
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

        internal Page(DeviceSession session, PageTarget target, HttpMessageInvoker server, DateTimeOffset now)
        {
            _server = server;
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
        /// <summary>Whose the cookies are that come with its requests; there from the ticket's swap on (<see cref="WebPageRelay"/>).</summary>
        internal PageCookies Cookies = new(default);
        internal HttpMessageInvoker? _server;
        internal Phase Phase = Phase.Opening;

        internal void Stop()
        {
            try { _stop.Cancel(); }
            catch (AggregateException ex) { DiagnosticLog.Log($"[WebPages] while closing: {ex.InnerException?.GetType().Name}"); }
        }
    }

    private readonly WebAuth _auth;
    private readonly Func<string?, int, HostPort?> _find;
    private readonly Func<string?, int, bool> _refused;
    private readonly object _lock = new();
    private Page? _page;
    /// <summary>What was last seen at this address, and on which device: another one still has what it saw before.</summary>
    private (string DeviceId, string? Host, int Port)? _shownLast;
    private (byte[] CookieHash, PageTarget Target)? _closedLast;
    private bool _disposed;

    /// <param name="find">The port on the computer of a terminal's session manager (<see cref="HostPorts.Find"/>).</param>
    /// <param name="refused">Ports no page is opened from, by the computer's connection key: BeagleTerm's own, and a browser's debugging port.</param>
    public WebPages(WebAuth auth, Func<string?, int, HostPort?> find, Func<string?, int, bool> refused)
    {
        (_auth, _find, _refused) = (auth, find, refused);
        auth.Pages = this;
    }

    /// <summary>The address the pages have, once <see cref="WebPageRelay"/> listens there; null while it does not, and then no page opens.</summary>
    public string? Address { get; internal set; }

    /// <summary>Ports a browser or Node is debugged on: whoever reaches one controls that program. The usual numbers only; one set by hand is not known.</summary>
    internal static bool IsDebugging(int port) => port is 9222 or 9229;

    /// <summary>A path that can stand in a Location header behind the page's address, and nothing else.</summary>
    internal static bool IsPath(string path) =>
        path.Length is > 0 and <= MaxPathChars && path[0] == '/' && path.All(c => c is > ' ' and < '\u007f' and not '\\');

    /// <summary>Opens a port for the sign-in that asked, on the computer <paramref name="sessionManagerId"/> names (null: this one). The page before it closes, whoever had it.</summary>
    public OpenedPage Open(DeviceSession session, string? sessionManagerId, int port, string path)
    {
        if (port is < 1 or > 65535 || !IsPath(path)) return new(null, null, "bad-request");
        if (_find(sessionManagerId, port) is not { } found) return new(null, null, "unreachable");
        if (_refused(found.Host, port)) return new(null, null, "port");
        var page = new Page(session, new PageTarget(found.Host, found.Computer, port, path), ServerOf(found), _auth.Time.GetUtcNow());
        Page? before;
        bool disposed;
        lock (_lock)
        {
            disposed = _disposed;
            before = _page;
            if (!disposed) _page = page;
        }
        if (disposed)
        {
            Close(page);
            return new(null, null, "closed");
        }
        PageTarget? closed = null;
        if (before is not null)
        {
            // Only one this phone had in a tab, which is still there.
            bool shown;
            lock (_lock) shown = before.Phase is Phase.Open && before.DeviceId == session.DeviceId;
            if (shown && !Over(before) && (before.Target.Host, before.Target.Port) != (found.Host, port)) closed = before.Target;
            Close(before);
        }
        // Listed before this look at the table: access taken away from here on finds the page (Cut).
        if (!Allowed(page))
        {
            Close(page);
            return new(null, null, "scope");
        }
        var ticket = WebDownloads.Random(32);
        var now = _auth.Time.GetUtcNow();
        lock (_lock)
        {
            if (page.Phase is not Phase.Opening) return new(null, null, "closed");
            (page.TicketHash, page.Used, page.Phase) = (WebDownloads.Hash(ticket), now, Phase.Waiting);
        }
        return new(page.Id, ticket, null, found.Computer, closed);
    }

    /// <summary>The ticket, once: the page, its cookie, and whether another dev server had this address before.</summary>
    public (Page Page, string Cookie, bool Changed)? Redeem(string ticket)
    {
        Sweep();
        var cookie = WebDownloads.Random(32);
        lock (_lock)
        {
            if (_page is not { Phase: Phase.Waiting, TicketHash: { } hash } page
                || !CryptographicOperations.FixedTimeEquals(hash, WebDownloads.Hash(ticket))) return null;
            (page.TicketHash, page.CookieHash, page.Phase, page.Used) = (null, WebDownloads.Hash(cookie), Phase.Open, _auth.Time.GetUtcNow());
            return (page, cookie, _shownLast != (page.DeviceId, page.Target.Host, page.Target.Port));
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
            // Only now: the browser has the cookie, so it did what the same answer said about the page before.
            _shownLast = (page.DeviceId, page.Target.Host, page.Target.Port);
            return page;
        }
    }

    /// <summary>The page a device has, for its app to name and to close.</summary>
    public (string Id, PageTarget Target)? Of(string deviceId)
    {
        Sweep();
        lock (_lock) return _page is { Phase: Phase.Waiting or Phase.Open } page && page.DeviceId == deviceId ? (page.Id, page.Target) : null;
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

    /// <summary>Closes the page when its time is over, or its phone may no longer have it.</summary>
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
                || (page.Phase is Phase.Open && now - page.Used >= IdleFor);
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

    /// <summary>The one end of a page, whatever the reason: nothing of it goes on.</summary>
    private void Close(Page page)
    {
        HttpMessageInvoker? server;
        lock (_lock)
        {
            if (page.Phase is Phase.Closed) return;
            page.Phase = Phase.Closed;
            if (ReferenceEquals(_page, page)) _page = null;
            if (page.CookieHash is { } cookie) _closedLast = (cookie, page.Target);
            (server, page._server) = (page._server, null);
        }
        page.Stop();
        // Its connections end with it, those that wait for the next request included.
        server?.Dispose();
    }

    private static HttpMessageInvoker ServerOf(HostPort port) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null,
        ConnectTimeout = ConnectPatience,
        RequestHeaderEncodingSelector = (_, _) => Encoding.Latin1,
        ResponseHeaderEncodingSelector = (_, _) => Encoding.Latin1,
        // Whatever address is asked for: this port and no other.
        ConnectCallback = (_, ct) => port.OpenAsync(ct),
    });

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        CloseIf(_ => true);
    }
}
