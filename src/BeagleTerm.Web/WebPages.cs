using System.Net;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Primitives;

namespace BeagleTerm.Web;

/// <summary>A page of a dev server: the port that was pressed, on the computer of the terminal it was pressed in.</summary>
/// <param name="Host">The computer's connection key; null is the web host's own.</param>
/// <param name="Computer">Its name, as the phone shows it.</param>
/// <param name="Path">Where the page starts: path and query, as the link had them.</param>
internal sealed record PageTarget(string? Host, string Computer, int Port, string Path);

/// <summary>What <see cref="WebPages.Open"/> answers: the page, its ticket and the computer it is on, or why not.</summary>
/// <param name="Address">The origin the page has, and its ticket works at.</param>
/// <param name="InTheWay">With the error <c>closes</c>: the server whose place this page would take. Nothing was closed.</param>
internal readonly record struct OpenedPage(string? Id, string? Ticket, string? Error = null, string? Computer = null, string? Address = null, PagePlace? InTheWay = null);

/// <summary>
/// The dev server pages paired phones have open, each at an address of its own among the few there are
/// (docs/design/web-client/DESIGN.md, "Localhost pages"; tests/Statewalk/models/checked/phone-page.kdl
/// and phone-page-addresses.kdl).
/// <para><b>Which address:</b> the one this server had before on this phone; else one no page has had there; else the one closed longest
/// ago, or unused longest when all are open. Only the last takes a place where a tab of another server may still be, and the phone has
/// to name that server's page first (<see cref="PagePlace.PageId"/>).</para>
/// <para>The app opens a port and gets a ticket (<see cref="Open"/>). The page's own address swaps it, once, for a cookie of its own
/// (<see cref="Redeem"/>), and every request there finds the page by its address and that cookie (<see cref="Find"/>).</para>
/// <para>It is the page of one sign-in of one device with Full terminal, and that is looked up for every request. Whatever ends the
/// page also ends what is on its way (<see cref="Close(Page)"/>).</para>
/// </summary>
internal sealed class WebPages : IDisposable
{
    /// <summary>What the names of the pages' cookies begin with. Cookies ignore ports, so each address has a name of its own.</summary>
    public const string CookieName = "__Host-bt_page";

    /// <summary>Of all phones together. A phone has as many as there are addresses.</summary>
    internal const int MaxPages = 16;

    internal static readonly TimeSpan TicketFor = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan LongestLife = TimeSpan.FromHours(8);
    internal static readonly TimeSpan ConnectPatience = TimeSpan.FromSeconds(10);
    private const int MaxPathChars = 2048;

    internal enum Phase { Opening, Waiting, Open, Closed }

    internal sealed class Page
    {
        private readonly CancellationTokenSource _stop = new();

        internal Page(DeviceSession session, PageTarget target, string address, HttpMessageInvoker server, DateTimeOffset now)
        {
            (_server, Address) = (server, address);
            (DeviceId, SessionId, Target, Created, Used, Ended) = (session.DeviceId, session.SessionId, target, now, now, _stop.Token);
        }

        public string Id { get; } = "pg_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        public PageTarget Target { get; }
        /// <summary>Its origin on the phone, <c>https://name:port</c>.</summary>
        public string Address { get; }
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
        internal bool Shown;
        /// <summary>What it has on its way, so that it cannot use up the other pages' share (<see cref="WebPageRelay"/>).</summary>
        internal int Connections, Sockets;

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
    private readonly List<Page> _pages = [];
    private readonly PagePlaces _places;
    private readonly Queue<(byte[] CookieHash, PageTarget Target)> _closedLast = [];
    private bool _disposed;

    /// <param name="find">The port on the computer of a terminal's session manager (<see cref="HostPorts.Find"/>).</param>
    /// <param name="refused">Ports no page is opened from, by the computer's connection key: BeagleTerm's own, and a browser's debugging port.</param>
    /// <param name="places">Which address each server had on each phone; without it that is known until the web host ends.</param>
    public WebPages(WebAuth auth, Func<string?, int, HostPort?> find, Func<string?, int, bool> refused, PagePlaces? places = null)
    {
        (_auth, _find, _refused, _places) = (auth, find, refused, places ?? new PagePlaces());
        auth.Pages = this;
    }

    /// <summary>The addresses pages can have, once <see cref="WebPageRelay"/> listens there; none while it does not, and then no page opens.</summary>
    public IReadOnlyList<string> Addresses { get; internal set; } = [];

    /// <summary>Whether a phone reaches an address now. One that is not shared, or not any more, gets no page.</summary>
    internal Func<string, bool> IsShared { private get; set; } = _ => true;

    /// <summary>The name of the page's cookie at an address.</summary>
    internal static string CookieFor(string address) => $"{CookieName}_{new Uri(address).Port}";

    /// <summary>Ports a browser or Node is debugged on: whoever reaches one controls that program. The usual numbers only; one set by hand is not known.</summary>
    internal static bool IsDebugging(int port) => port is 9222 or 9229;

    /// <summary>A path that can stand in a Location header behind the page's address, and nothing else.</summary>
    internal static bool IsPath(string path) =>
        path.Length is > 0 and <= MaxPathChars && path[0] == '/' && path.All(c => c is > ' ' and < '\u007f' and not '\\');

    /// <summary>Opens a port for the sign-in that asked, on the computer <paramref name="sessionManagerId"/> names (null: this one).</summary>
    /// <param name="over">The page whose place this one may take (<see cref="PagePlace.PageId"/>), after the user was told.</param>
    public OpenedPage Open(DeviceSession session, string? sessionManagerId, int port, string path, string? over = null)
    {
        if (port is < 1 or > 65535 || !IsPath(path)) return new(null, null, "bad-request");
        if (_find(sessionManagerId, port) is not { } found) return new(null, null, "unreachable");
        if (_refused(found.Host, port)) return new(null, null, "port");
        // A page whose time is over is not open, and its address is free.
        Sweep();
        var now = _auth.Time.GetUtcNow();
        Page page;
        Page? before;
        var addresses = Addresses.Where(IsShared).ToArray();
        lock (_lock)
        {
            if (_disposed || addresses.Length == 0) return new(null, null, "closed");
            var address = Choose(addresses, session.DeviceId, found.Host, port);
            if (_places.At(session.DeviceId, address) is { } place && !place.Is(found.Host, port) && place.PageId != over)
                return new(null, null, "closes", InTheWay: place);
            before = _pages.Find(p => p.DeviceId == session.DeviceId && p.Address == address);
            if (before is null && _pages.Count >= MaxPages) return new(null, null, "full");
            page = new Page(session, new PageTarget(found.Host, found.Computer, port, path), address, ServerOf(found), now);
            if (before is not null) _pages.Remove(before);
            _pages.Add(page);
        }
        if (before is not null) Close(before);
        // Listed before this look at the table: access taken away from here on finds the page (Cut).
        if (!Allowed(page))
        {
            Close(page);
            return new(null, null, "scope");
        }
        var ticket = WebDownloads.Random(32);
        now = _auth.Time.GetUtcNow();
        lock (_lock)
        {
            if (page.Phase is not Phase.Opening) return new(null, null, "closed");
            (page.TicketHash, page.Used, page.Phase) = (WebDownloads.Hash(ticket), now, Phase.Waiting);
        }
        return new(page.Id, ticket, null, found.Computer, page.Address);
    }

    /// <summary>The address for a server's page on a phone, by the order this class names. The caller holds the lock.</summary>
    private string Choose(string[] addresses, string deviceId, string? host, int port)
    {
        Page? OpenAt(string address) => _pages.Find(p => p.DeviceId == deviceId && p.Address == address);
        PagePlace? PlaceAt(string address) => _places.At(deviceId, address);
        bool Has(string address) => OpenAt(address) is { } open
            ? (open.Target.Host, open.Target.Port) == (host, port)
            : PlaceAt(address)?.Is(host, port) == true;
        return addresses.FirstOrDefault(Has)
            ?? addresses.FirstOrDefault(a => OpenAt(a) is null && PlaceAt(a) is null)
            ?? addresses.Where(a => OpenAt(a) is null).MinBy(a => PlaceAt(a)!.Used)
            ?? addresses.MinBy(a => OpenAt(a)!.Used)!;
    }

    /// <summary>The ticket, once and at its own address: the page and its cookie.</summary>
    public (Page Page, string Cookie)? Redeem(string address, string ticket)
    {
        Sweep();
        var hash = WebDownloads.Hash(ticket);
        var cookie = WebDownloads.Random(32);
        lock (_lock)
        {
            if (_pages.Find(p => p.Address == address && p is { Phase: Phase.Waiting, TicketHash: { } own }
                    && CryptographicOperations.FixedTimeEquals(own, hash)) is not { } page) return null;
            (page.TicketHash, page.CookieHash, page.Phase, page.Used) = (null, WebDownloads.Hash(cookie), Phase.Open, _auth.Time.GetUtcNow());
            return (page, cookie);
        }
    }

    /// <summary>The open page a cookie stands for at an address, if its phone may still have it; a request found it, so it is in use.</summary>
    public Page? Find(string address, string? cookie)
    {
        if (string.IsNullOrEmpty(cookie) || cookie.Length > 128) return null;
        var hash = WebDownloads.Hash(cookie);
        Page? page;
        lock (_lock)
            page = _pages.Find(p => p.Address == address && p is { Phase: Phase.Open, CookieHash: { } own }
                && CryptographicOperations.FixedTimeEquals(own, hash));
        if (page is null) return null;
        if (Over(page) || !Allowed(page))
        {
            Close(page);
            return null;
        }
        lock (_lock)
        {
            if (page.Phase is not Phase.Open) return null;
            page.Used = _auth.Time.GetUtcNow();
            return page;
        }
    }

    /// <summary>The pages a device has, for its app to name and to close. Loaded: its cookie came back, so the browser has the page.</summary>
    public (string Id, PageTarget Target, bool Loaded)[] Of(string deviceId)
    {
        Sweep();
        lock (_lock) return _pages.Where(p => p.DeviceId == deviceId && p.Phase is Phase.Waiting or Phase.Open).Select(p => (p.Id, p.Target, p.Shown)).ToArray();
    }

    /// <summary>What the closed page of this cookie was, to say which one it is that is closed.</summary>
    public PageTarget? Closed(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie) || cookie.Length > 128) return null;
        var hash = WebDownloads.Hash(cookie);
        lock (_lock) return _closedLast.FirstOrDefault(c => CryptographicOperations.FixedTimeEquals(c.CookieHash, hash)).Target;
    }

    /// <summary>
    /// Says whose the cookies are that the browser has as this page opens. The server that had its address before on this phone, or null when
    /// nothing is known of one; its cookies are to be expired when it was another.
    /// </summary>
    internal PagePlace? TakeCookies(Page page, StringValues sent)
    {
        lock (_lock)
        {
            var before = _places.At(page.DeviceId, page.Address);
            var beside = _places.CookiesBeside(page.DeviceId, page.Address);
            if (before?.Cookies is { } own && before.Is(page.Target.Host, page.Target.Port))
            {
                page.Cookies = own;
                own.OpenedAgain(sent, beside);
            }
            else page.Cookies = new PageCookies(sent, before?.Cookies, beside);
            return before;
        }
    }

    /// <summary>Only now is the address this page's: its cookie came back, so the browser did what the same answer said about the one before.</summary>
    internal void Shows(Page page)
    {
        lock (_lock)
        {
            // A page ends before the next one gets its ticket, so a late request of this one cannot take the next one's place.
            if (page.Shown || page.Phase is not Phase.Open) return;
            page.Shown = true;
            // Nobody knows the cookies of the page before after this, so the pages that are there keep them from their servers.
            if (_places.At(page.DeviceId, page.Address)?.Cookies is { } gone && gone != page.Cookies)
            {
                // Those that are opening are in no place yet, and get what the browser has with their first request.
                var opening = _pages.Where(p => p != page && p.DeviceId == page.DeviceId && p is { Phase: Phase.Open, Shown: false }).Select(p => p.Cookies);
                PageCookies[] beside = [.. _places.CookiesBeside(page.DeviceId, page.Address).Concat(opening).Distinct()];
                foreach (var other in beside) other.KeepFrom(gone);
                page.Cookies.KeepFrom(gone, beside);
            }
            _places.Put(PlaceOf(page));
        }
    }

    /// <summary>The cookies of this phone's other pages, which come along with every request of this one.</summary>
    internal PageCookies[] CookiesBeside(Page page)
    {
        lock (_lock) return _places.CookiesBeside(page.DeviceId, page.Address);
    }

    private PagePlace PlaceOf(Page page) =>
        new(page.DeviceId, page.Address, page.Id, page.Target.Host, page.Target.Computer, page.Target.Port, _auth.Time.GetUtcNow()) { Cookies = page.Cookies };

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

    /// <summary>Closes each page whose time is over, or whose phone may no longer have it.</summary>
    public void Sweep()
    {
        Page[] pages;
        lock (_lock) pages = [.. _pages];
        foreach (var page in pages)
            if (Over(page) || !Allowed(page)) Close(page);
    }

    /// <summary>Forgets which addresses the phones had that are removed.</summary>
    public void Forget()
    {
        lock (_lock) _places.Keep(id => _auth.Store.GetWebDevice(id) is { IsActive: true });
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
        Page[] pages;
        lock (_lock) pages = [.. _pages.Where(match)];
        foreach (var page in pages) Close(page);
    }

    /// <summary>The one end of a page, whatever the reason: nothing of it goes on.</summary>
    private void Close(Page page)
    {
        HttpMessageInvoker? server;
        lock (_lock)
        {
            if (page.Phase is Phase.Closed) return;
            page.Phase = Phase.Closed;
            _pages.Remove(page);
            if (page.CookieHash is { } cookie)
            {
                if (_closedLast.Count >= MaxPages) _closedLast.Dequeue();
                _closedLast.Enqueue((cookie, page.Target));
            }
            // The time it closed, unless its place is another page's already. Those of a removed phone go with Forget.
            if (page.Shown && _places.At(page.DeviceId, page.Address)?.PageId == page.Id) _places.Put(PlaceOf(page));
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
