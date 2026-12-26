using System.Text.RegularExpressions;

namespace BeagleTerm.Web;

/// <summary>What the web host does with one request, decided before anything is read or served.</summary>
internal readonly record struct WebDecision(int Status, string? Reason)
{
    /// <summary>Serve the static file the path names (it may still be a 404).</summary>
    public static WebDecision Serve { get; } = new(200, null);

    public bool Serves => Reason is null;

    public static WebDecision Refuse(int status, string reason) => new(status, reason);
}

/// <summary>
/// The web host's request rules, pure so every one of them is tested without a socket
/// (docs/design/web-client/DESIGN.md, "Request checks").
///
/// <list type="bullet">
/// <item><b>Host</b> is one of an exact list: <c>127.0.0.1:&lt;port&gt;</c> (tests, and the local end of
/// <c>tailscale serve</c>) and each configured name, as the browser writes it (<c>box.tailnet.ts.net:8443</c>).
/// No wildcard is accepted, so a DNS-rebinding page cannot reach the host under a name of its own.</item>
/// <item><b>Origin</b>, when a request carries one, matches exactly: <c>http://127.0.0.1:&lt;port&gt;</c>, or
/// <c>https://</c> plus a configured name. <c>null</c> and every other origin are refused. No CORS header is
/// ever sent, so no other origin can read a response either.</item>
/// <item><b>Caller</b> (<see cref="CallerAllowed"/>): a request a page of any other origin caused is refused on every
/// address, a page on another port of the same name included. Only opening a page of the app in a tab is left.</item>
/// <item><b>WebSocket</b>: every upgrade is refused with 403. No device can authenticate yet (pairing is W3),
/// and an unauthenticated socket would be a window with the user's authority.</item>
/// <item><b>Paths</b>: <c>/session-file</c> (arbitrary files on any host the window reaches) and
/// <c>/plugins/*</c> (plugin code) are refused; only <c>GET</c>/<c>HEAD</c> of the static frontend is served.</item>
/// </list>
/// </summary>
internal sealed partial class WebRequestPolicy
{
    private readonly Func<int> _port;
    private readonly string[] _names;

    /// <param name="port">The port the host is bound to (read per request: a test binds port 0).</param>
    /// <param name="allowedHosts">Configured names, <c>name</c> or <c>name:port</c>, exactly as the browser sends Host.</param>
    public WebRequestPolicy(Func<int> port, IEnumerable<string> allowedHosts)
    {
        _port = port;
        _names = allowedHosts.Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).Distinct().ToArray();
        foreach (var name in _names)
            if (!IsValidHostEntry(name))
                throw new ArgumentException($"Not a host name: {name}", nameof(allowedHosts));
    }

    /// <summary>The configured names (normalised).</summary>
    public IReadOnlyList<string> Names => _names;

    /// <summary>
    /// A host entry a user may configure: DNS labels, at least one dot, an optional port. Never an IP literal
    /// other than through the built-in loopback entry, never a wildcard.
    /// </summary>
    public static bool IsValidHostEntry(string entry) => HostEntry().IsMatch(entry);

    [GeneratedRegex(@"^(?=.{1,253}(:|$))([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?(:[1-9][0-9]{0,4})?$")]
    private static partial Regex HostEntry();

    private string Loopback => $"127.0.0.1:{_port()}";

    public bool HostAllowed(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var h = host.ToLowerInvariant();
        return h == Loopback || _names.Contains(h, StringComparer.Ordinal);
    }

    /// <summary>An Origin header's value is allowed: absent (a same-origin navigation), or an exact match.</summary>
    public bool OriginAllowed(string? origin)
    {
        if (origin is null) return true;
        var o = origin.ToLowerInvariant();
        if (o == "http://" + Loopback) return true;
        foreach (var name in _names)
            if (o == "https://" + name) return true;
        return false;
    }

    /// <summary>
    /// The browser's own word on who caused a request (Fetch Metadata), one rule for every address. Another port of this name is
    /// another origin but the <c>same-site</c>, so a SameSite cookie comes along and a plain GET names no Origin: only this tells it
    /// apart. Allowed are the app itself (<c>same-origin</c>), the user's own act (<c>none</c>: an address typed, a home screen
    /// icon, a notification), and a link that opens a page of the app in a tab of its own: never a frame, never <c>/api/</c>, never
    /// a socket. A client that sends no such header (a browser from before it, or no browser) is left to the Origin and session checks.
    /// </summary>
    /// <param name="path">The request path, already unescaped.</param>
    public static bool CallerAllowed(string method, string path, bool upgrade, string? site, string? mode, string? dest) =>
        string.IsNullOrEmpty(site) || site is "same-origin" or "none"
        || (!upgrade && method is "GET" or "HEAD" && mode == "navigate" && dest == "document"
            && !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase));

    /// <summary>The paths the window serves from its backend and the web host never does.</summary>
    public static bool IsRefusedPath(string path) =>
        path.Equals("/session-file", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/session-file/", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/plugins", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/plugins/", StringComparison.OrdinalIgnoreCase);

    /// <param name="path">The request path, already unescaped.</param>
    /// <param name="upgrade">The request asks to switch protocols (an Upgrade header, or an extended CONNECT).</param>
    public WebDecision Decide(string method, string path, string? host, string? origin, bool upgrade)
    {
        if (!HostAllowed(host)) return WebDecision.Refuse(400, "Bad host");
        if (!OriginAllowed(origin)) return WebDecision.Refuse(403, "Bad origin");
        if (upgrade) return WebDecision.Refuse(403, "Not allowed");
        if (method is not ("GET" or "HEAD")) return WebDecision.Refuse(405, "Method not allowed");
        if (IsRefusedPath(path)) return WebDecision.Refuse(404, "Not found");
        return WebDecision.Serve;
    }

    /// <summary>Sent on every response, refusals included. Never a CORS header.</summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> SecurityHeaders =
    [
        // data: a picture written into a message. It is fetched from nowhere, and as an image nothing in it runs.
        new("Content-Security-Policy", "default-src 'self'; img-src 'self' data:"),
        new("Referrer-Policy", "no-referrer"),
        new("X-Frame-Options", "DENY"),
        new("X-Content-Type-Options", "nosniff"),
        new("Cache-Control", "no-store"),
        // The same rule as CallerAllowed, kept by the browser: no other origin embeds a script, a picture or a file from here.
        new("Cross-Origin-Resource-Policy", "same-origin"),
        // A page that opened the app keeps no hold of its window: it cannot send the tab elsewhere later, or close it.
        new("Cross-Origin-Opener-Policy", "same-origin"),
    ];

    /// <summary>The empty page a program's own page is drawn in (public/frame.html), framed by the app.</summary>
    public const string FramePagePath = "/frame.html";

    /// <summary>Whether a request path leads to that page's file, in any spelling (<c>//frame.html</c>; another case where files have none).</summary>
    public static bool IsFramePage(string wwwroot, string path) => string.Equals(
        Path.GetFullPath(Path.Combine(wwwroot, path.TrimStart('/'))),
        Path.GetFullPath(Path.Combine(wwwroot, FramePagePath.TrimStart('/'))), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What takes the place of <see cref="SecurityHeaders"/> on that one page, whoever asks for it: an origin of its own, scripts and
    /// styles written into it, no network, no address but the app's around it. It holds nothing and reads no session; the program's page
    /// reaches it over a channel from the app. The policy is the one the page carries itself.
    /// </summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> FramePageHeaders =
    [
        new("Content-Security-Policy", "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; font-src data:; media-src data: blob:; connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors 'self'"),
        new("Referrer-Policy", "no-referrer"),
        new("X-Frame-Options", "SAMEORIGIN"),
        new("X-Content-Type-Options", "nosniff"),
        new("Cache-Control", "no-store"),
    ];
}
