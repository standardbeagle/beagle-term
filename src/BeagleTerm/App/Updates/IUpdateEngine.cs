namespace BeagleTerm.App.Updates;

/// <summary>A newer release the engine found. <see cref="Handle"/> is the engine's own token.</summary>
internal sealed record UpdateOffer(string Version, string? Notes, long SizeBytes, object Handle);

/// <summary>
/// What <see cref="UpdateService"/> needs from an installer technology, so scheduling and state
/// handling can be tested without one. The shipped implementation is Velopack.
/// </summary>
internal interface IUpdateEngine
{
    /// <summary>False for a dev build: there is nothing to update in place. A Velopack portable copy is installed in this
    /// sense (it carries Update.exe and its version) and updates in place like a Setup install.</summary>
    bool IsInstalled { get; }
    string CurrentVersion { get; }
    Task<UpdateOffer?> CheckAsync(CancellationToken ct);
    Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct);
    /// <summary>
    /// Non-null when this install cannot update itself: the command the user runs to upgrade (Linux and macOS, where
    /// re-running the installer upgrades in place). The service then only reports a newer release; it never downloads.
    /// </summary>
    string? ManualUpgradeCommand => null;
    /// <summary>Swaps the new version in and relaunches. Does not return on success.</summary>
    void ApplyAndRestart(UpdateOffer offer);
}
