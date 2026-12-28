using System.Web;
using BeagleTerm.App.Handlers;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App;

/// <summary>
/// Serves the frontend and its backend-fed routes inside the packaged Photino app, where no HTTP
/// listener runs (that is <see cref="DevServer"/>'s job). The window loads the page from an origin
/// this class answers for, so the page is same-origin with <c>/session-file</c> (viewer iframes)
/// and <c>/plugins/...</c> (dynamic widget imports) and the frontend's relative URLs resolve
/// exactly as they do behind the Vite proxy in development. Loading from <c>file://</c> could not
/// do this: a module import from an opaque file origin is a CORS failure.
///
/// <para>
/// <b>The origin differs by platform, because the engines differ.</b> WebKit (macOS, Linux) navigates
/// to a registered custom scheme, so there it is <c>beagle://app</c>. WebView2 does NOT: it only
/// navigates to a custom scheme registered with the environment before it is created, which
/// Photino.Native does not do — it intercepts requests and nothing more. A top-level
/// <c>beagle://</c> navigation was simply refused and the window stayed on about:blank. So on
/// Windows the page is served from <c>https://beagle.localhost</c>, the WebView2-documented
/// pattern of a reserved host answered by request interception: `.localhost` never resolves off the
/// machine, and every other https host is passed through to the network untouched
/// (<see cref="Owns"/>). (WebKit, conversely, refuses a handler for http/https.)
/// </para>
/// </summary>
internal sealed class PackagedResourceServer
{
    public const string CustomSchemeOrigin = "beagle://app";
    public const string WindowsOrigin = "https://beagle.localhost";

    /// <summary>The origin the packaged page is served from on this platform.</summary>
    public static string OriginForPlatform => OperatingSystem.IsWindows() ? WindowsOrigin : CustomSchemeOrigin;

    private readonly Uri _origin;
    private readonly string _wwwroot;
    private readonly ViewFileServer _viewFileServer;
    private readonly SessionContextManager _sessionContextManager;
    private readonly PluginService _pluginService;
    private readonly string? _pageKeyHalf;

    public PackagedResourceServer(
        string wwwroot,
        ViewFileServer viewFileServer,
        SessionContextManager sessionContextManager,
        PluginService pluginService,
        string origin = CustomSchemeOrigin,
        string? pageKeyHalf = null)
    {
        _pageKeyHalf = pageKeyHalf;
        _origin = new Uri(origin, UriKind.Absolute);
        _wwwroot = Path.GetFullPath(wwwroot);
        _viewFileServer = viewFileServer;
        _sessionContextManager = sessionContextManager;
        _pluginService = pluginService;
    }

    /// <summary>The scheme Photino must route to this server.</summary>
    public string Scheme => _origin.Scheme;

    /// <summary>The page the window loads.</summary>
    public Uri IndexUrl => new(_origin, "/index.html");

    /// <summary>
    /// Whether a request is this server's to answer: same scheme, host and port as the origin. On
    /// Windows the handler sees EVERY https request, and anything that is not ours must go to the
    /// network as it would without the handler.
    /// </summary>
    public bool Owns(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme.Equals(_origin.Scheme, StringComparison.OrdinalIgnoreCase)
        && uri.Host.Equals(_origin.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == _origin.Port;

    /// <summary>Resolve a request URL on this server's origin to a response body.</summary>
    public async Task<ServedContent> ResolveAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Owns(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return ServedContent.Error(400, "Bad request");

        var path = Uri.UnescapeDataString(uri.AbsolutePath);

        // Half of what the page needs to be heard on the window's channel. Readable from this origin only: no web view
        // is sent a CORS header with it (Photino sends the content type alone).
        if (path.Equals(WindowPageKey.Route, StringComparison.Ordinal) && _pageKeyHalf is not null)
            return ServedContent.Ok(System.Text.Encoding.ASCII.GetBytes(_pageKeyHalf), "application/json");

        if (path.Equals("/session-file", StringComparison.Ordinal))
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            return Inert(await _viewFileServer.ResolveAsync(
                query["path"], query["session"], _sessionContextManager, cancellationToken));
        }

        if (path.StartsWith("/plugins/", StringComparison.Ordinal))
            return ResolvePluginAsset(path["/plugins/".Length..]);

        return ResolveStaticFile(_wwwroot, path);
    }

    /// <summary>
    /// A session file as this origin may serve it: never a document that can run script. The origin is the
    /// window page's own, and the web view's request interception sends a content type and no other header, so the
    /// policy (and the nosniff) <see cref="ViewFileServer"/> adds over HTTP cannot be sent from here. A type that is not
    /// on the list of inert ones is therefore plain text, and what is sent is the list's own string, never the host's. The viewer shows a page or an SVG from the loopback file server
    /// (<see cref="MediaServer"/>: another origin, with the policy); this route is its fallback.
    /// </summary>
    internal static ServedContent Inert(ServedContent served) =>
        served with { ContentType = HostMediaType.InertOrPlainText(served.ContentType) };

    private ServedContent ResolvePluginAsset(string remaining)
    {
        var slash = remaining.IndexOf('/');
        if (slash <= 0 || slash == remaining.Length - 1)
            return ServedContent.Error(400, "Bad request");

        var asset = _pluginService.GetPluginAsset(remaining[..slash], remaining[(slash + 1)..]);
        return asset is null
            ? ServedContent.Error(404, "Not found")
            : ServedContent.Ok(asset.Value.content, asset.Value.contentType);
    }

    /// <summary>
    /// A file under <paramref name="wwwroot"/> for a request path (already unescaped), or 404. Shared by the
    /// packaged window and the web host (<c>WebHost</c> (src/BeagleTerm.Web)), which serves only this.
    ///
    /// <para>
    /// Containment is a prefix test on the normalised full path, compared the way the file system compares
    /// names: case-insensitively on Windows and macOS, ordinally on Linux, where <c>WWWROOT2</c> beside
    /// <c>wwwroot</c> is a different directory (the test used to be case-insensitive everywhere). A NUL or a
    /// backslash in the request path is refused outright rather than left to the platform's reading of it.
    /// </para>
    /// </summary>
    internal static ServedContent ResolveStaticFile(string wwwroot, string path)
    {
        if (path.Contains('\0') || path.Contains('\\'))
            return ServedContent.Error(404, "Not found");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wwwroot));
        var relative = path.TrimStart('/');
        if (relative.Length == 0) relative = "index.html";

        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, PathComparison))
            return ServedContent.Error(404, "Not found");

        return File.Exists(full)
            ? ServedContent.Ok(File.ReadAllBytes(full), MimeTypes.GetMimeType(full))
            : ServedContent.Error(404, "Not found");
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
}
