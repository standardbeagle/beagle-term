using System.Text;
using Velopack.Sources;

namespace BeagleTerm.App.Updates;

/// <summary>
/// Wraps Velopack's downloader so a release feed is returned only if its detached signature
/// (<c>&lt;feed&gt;.sig</c>) verifies. Everything else is passed through: packages are checked by
/// Velopack against the hashes the (now authentic) feed carries. https is required, so a
/// downgrade to http cannot be used to serve a different feed to a network observer.
/// </summary>
internal sealed class SignedFeedDownloader : IFileDownloader
{
    private readonly IFileDownloader _inner;
    private readonly UpdateFeedVerifier _verifier;

    public SignedFeedDownloader(IFileDownloader inner, UpdateFeedVerifier verifier)
    {
        _inner = inner;
        _verifier = verifier;
    }

    internal static bool IsFeed(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath : url;
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.StartsWith("releases.", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static void RequireHttps(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Update sources must be https.");
    }

    public async Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
    {
        RequireHttps(url);
        var bytes = await _inner.DownloadBytes(url, headers, timeout).ConfigureAwait(false);
        if (!IsFeed(url)) return bytes;

        var sig = await _inner.DownloadString(url + ".sig", headers, timeout).ConfigureAwait(false);
        if (!_verifier.Verify(bytes, sig))
            throw new InvalidOperationException("The update feed's signature did not verify; ignoring it.");
        return bytes;
    }

    public async Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30)
    {
        if (!IsFeed(url))
        {
            RequireHttps(url);
            return await _inner.DownloadString(url, headers, timeout).ConfigureAwait(false);
        }
        return new UTF8Encoding(false).GetString(await DownloadBytes(url, headers, timeout).ConfigureAwait(false));
    }

    public Task DownloadFile(string url, string targetFile, Action<int> progress,
        IDictionary<string, string>? headers = null, double timeout = 30, CancellationToken cancelToken = default)
    {
        RequireHttps(url);
        return _inner.DownloadFile(url, targetFile, progress, headers, timeout, cancelToken);
    }
}
