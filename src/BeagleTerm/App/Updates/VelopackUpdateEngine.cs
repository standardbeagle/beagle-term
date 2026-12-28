using BeagleTerm.Networking;
using Velopack;
using Velopack.Sources;

namespace BeagleTerm.App.Updates;

/// <summary>
/// Velopack's downloader over <see cref="SystemProxyHandler"/>. Each address is asked for once: Velopack's own asks again in
/// lower case after any failure, which for a proxy that refused is a second try at the same refusal.
/// </summary>
internal sealed class SystemProxyDownloader(Func<HttpClientHandler>? handler = null) : HttpClientFileDownloader
{
    protected override HttpClientHandler CreateHttpClientHandler() => handler?.Invoke() ?? new SystemProxyHandler();
    protected override Task<T> TryDownloadThenLowercase<T>(Func<string, Task<T>> downloadFunc, string url) => downloadFunc(url);
}

internal sealed class VelopackUpdateEngine : IUpdateEngine
{
    private readonly UpdateManager _manager;

    /// <param name="feedBaseOverride">
    /// <c>BEAGLE_UPDATE_URL</c>: a fixed directory holding the feed. Null reads the releases repository.
    /// </param>
    public VelopackUpdateEngine(string? feedBaseOverride, string? channel)
    {
        _manager = new UpdateManager(CreateSource(feedBaseOverride), new UpdateOptions { ExplicitChannel = channel });
    }

    /// <summary>
    /// The releases repository is read through Velopack's <see cref="GithubSource"/>, which lists its releases and
    /// takes <c>releases.&lt;channel&gt;.json</c> from every recent one that has it. It used to be a
    /// <see cref="SimpleWebSource"/> over <c>releases/latest/download/</c>, but GitHub's "latest" is the newest
    /// release that is NOT a prerelease, and the release workflow publishes every beta as one: a beta install asked
    /// the stable release for <c>releases.beta-win.json</c>, got a 404, and never saw an update. Prereleases are
    /// included for every channel, which is safe because each channel reads only its own feed file. No token: the
    /// repository is public, and without one the assets come by their browser URLs
    /// (<c>…/releases/download/&lt;tag&gt;/releases.&lt;channel&gt;.json</c>), so <see cref="SignedFeedDownloader"/>
    /// still recognises the feed and fetches its <c>.sig</c> beside it.
    /// </summary>
    internal static IUpdateSource CreateSource(string? feedBaseOverride)
    {
        var downloader = new SignedFeedDownloader(new SystemProxyDownloader(), new UpdateFeedVerifier());
        return string.IsNullOrWhiteSpace(feedBaseOverride)
            ? new GithubSource(UpdateTrust.ReleasesRepoUrl, accessToken: null, prerelease: true, downloader)
            : new SimpleWebSource(feedBaseOverride, downloader);
    }

    public bool IsInstalled => _manager.IsInstalled;
    public string CurrentVersion => _manager.CurrentVersion?.ToString() ?? "dev";

    public async Task<UpdateOffer?> CheckAsync(CancellationToken ct)
    {
        var info = await _manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
        if (info is null) return null;
        var target = info.TargetFullRelease;
        return new UpdateOffer(target.Version.ToString(), target.NotesMarkdown, target.Size, info);
    }

    public Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct)
        => _manager.DownloadUpdatesAsync((UpdateInfo)offer.Handle, progress, ct);

    public void ApplyAndRestart(UpdateOffer offer)
        => _manager.ApplyUpdatesAndRestart(((UpdateInfo)offer.Handle).TargetFullRelease);
}
