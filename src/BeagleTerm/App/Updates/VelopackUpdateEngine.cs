using Velopack;
using Velopack.Sources;

namespace BeagleTerm.App.Updates;

internal sealed class VelopackUpdateEngine : IUpdateEngine
{
    private readonly UpdateManager _manager;

    public VelopackUpdateEngine(string feedBase, string? channel)
    {
        var source = new SimpleWebSource(feedBase,
            new SignedFeedDownloader(new HttpClientFileDownloader(), new UpdateFeedVerifier()));
        _manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = channel });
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
