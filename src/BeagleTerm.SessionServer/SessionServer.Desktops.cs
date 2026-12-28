using BeagleTerm.Store;

namespace BeagleTerm.SessionServer;

/// <summary>What the daemon tells the user about the file with their desktops, and the daily copy of it.</summary>
public sealed partial class SessionServer
{
    private StoreCopyTimer? _desktopCopies;

    /// <summary>Program only, once this server serves: a test daemon's file is nobody's to keep.</summary>
    internal void KeepDesktopCopies(string path) =>
        _desktopCopies = new StoreCopyTimer(path, m => ServerLog.Log($"desktops: {m}"), () => _hostNotices.DesktopsDamaged(path));

    /// <summary>Says once per folder that the desktops are kept on a network share, and takes it back once they are not.</summary>
    internal void ReportDataFolderPlace(string path)
    {
        if (!BeagleTerm.Utilities.BeagleTermPaths.IsDefaultInstance) return; // the steps are for the folder every user has
        var to = DataFolderPlace.Suggested;
        _hostNotices.DataOnShare(DataFolderPlace.ShareOf(path), Path.GetDirectoryName(path)!, to,
            DataFolderPlace.HowToSet(to, BeagleTerm.Utilities.PathSettings.Current));
    }

    /// <summary>Says once that a damaged or lost file was replaced; null: it was sound, so an earlier word about damage goes. Not said (the notice was not stored): the next start says it.</summary>
    internal void ReportReplacedDesktops(StoreRecovery? recovered)
    {
        if (recovered is null) { _hostNotices.DesktopsSound(); return; }
        List<string> names = recovered.CopyTakenAt is null ? [] : [.. _desktopStore.GetAllDesktops().Select(d => d.Name)];
        if (_hostNotices.DesktopsReplaced(recovered.DamagedFile, recovered.CopyTakenAt, names)) recovered.Told();
    }
}
