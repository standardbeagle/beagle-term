using System.Web;
using BeagleTerm.App.Handlers;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App;

/// <summary>
/// Serves the frontend and its backend-fed routes inside the packaged Photino app, where no HTTP
/// listener runs (that is <see cref="DevServer"/>'s job). The window loads
/// <c>beagle://app/index.html</c> through a custom scheme, so the page is same-origin with
/// <c>/session-file</c> (viewer iframes) and <c>/plugins/...</c> (dynamic widget imports) and the
/// frontend's relative URLs resolve exactly as they do behind the Vite proxy in development.
/// Loading from <c>file://</c> could not do this: a module import from an opaque file origin is
/// a CORS failure, and a custom scheme cannot attach CORS headers.
/// </summary>
internal sealed class PackagedResourceServer
{
    public const string Scheme = "beagle";
    public const string Host = "app";
    public static string IndexUrl => $"{Scheme}://{Host}/index.html";

    private readonly string _wwwroot;
    private readonly ViewFileServer _viewFileServer;
    private readonly SessionContextManager _sessionContextManager;
    private readonly PluginService _pluginService;

    public PackagedResourceServer(
        string wwwroot,
        ViewFileServer viewFileServer,
        SessionContextManager sessionContextManager,
        PluginService pluginService)
    {
        _wwwroot = Path.GetFullPath(wwwroot);
        _viewFileServer = viewFileServer;
        _sessionContextManager = sessionContextManager;
        _pluginService = pluginService;
    }

    /// <summary>Resolve a custom-scheme request URL to a response body.</summary>
    public async Task<ServedContent> ResolveAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase))
            return ServedContent.Error(400, "Bad request");

        var path = Uri.UnescapeDataString(uri.AbsolutePath);

        if (path.Equals("/session-file", StringComparison.Ordinal))
        {
            var query = HttpUtility.ParseQueryString(uri.Query);
            return await _viewFileServer.ResolveAsync(
                query["path"], query["session"], _sessionContextManager, cancellationToken);
        }

        if (path.StartsWith("/plugins/", StringComparison.Ordinal))
            return ResolvePluginAsset(path["/plugins/".Length..]);

        return ResolveStaticFile(path);
    }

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

    private ServedContent ResolveStaticFile(string path)
    {
        var relative = path.TrimStart('/');
        if (relative.Length == 0) relative = "index.html";

        var full = Path.GetFullPath(Path.Combine(_wwwroot, relative));
        if (!full.StartsWith(_wwwroot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return ServedContent.Error(404, "Not found");

        return File.Exists(full)
            ? ServedContent.Ok(File.ReadAllBytes(full), MimeTypes.GetMimeType(full))
            : ServedContent.Error(404, "Not found");
    }
}
