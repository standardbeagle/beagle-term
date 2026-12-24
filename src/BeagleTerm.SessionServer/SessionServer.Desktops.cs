using BeagleTerm.Store;

namespace BeagleTerm.SessionServer;

/// <summary>What the daemon tells the user about the file with their desktops, and the daily copy of it.</summary>
public sealed partial class SessionServer
{
    private StoreCopyTimer? _desktopCopies;

    /// <summary>Program only, once this server serves: a test daemon's file is nobody's to keep.</summary>
    internal void KeepDesktopCopies(string path) =>
        _desktopCopies = new StoreCopyTimer(path, m => ServerLog.Log($"desktops: {m}"), () => _hostNotices.DesktopsDamaged(path));

    /// <summary>Says once that a damaged file was replaced. Not said (the notice was not stored): the next start says it.</summary>
    internal void ReportReplacedDesktops(StoreRecovery recovered)
    {
        List<string> names = recovered.CopyTakenAt is null ? [] : [.. _desktopStore.GetAllDesktops().Select(d => d.Name)];
        if (_hostNotices.DesktopsReplaced(recovered.DamagedFile, recovered.CopyTakenAt, names)) recovered.Told();
    }
}
