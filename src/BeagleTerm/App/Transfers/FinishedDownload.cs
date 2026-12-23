using BeagleTerm.Utilities;

namespace BeagleTerm.App.Transfers;

/// <summary>
/// The last step of a download: every byte is here, and only the name is missing. Nothing in this step may cost the user
/// the bytes, so it takes the first free name, waits out whoever holds the file for a moment, and if the name still cannot
/// be had it keeps what arrived and says where.
/// </summary>
internal static class FinishedDownload
{
    /// <summary>How a rename and a wait are done; tests replace them to force each refusal.</summary>
    internal sealed record Steps(Action<string, string> Move, Func<TimeSpan, CancellationToken, Task> Wait)
    {
        public static Steps ForFile { get; } = new(MoveFileToNewName, Task.Delay);
        public static Steps ForFolder { get; } = new(Directory.Move, Task.Delay);
    }

    /// <summary>
    /// Renames <paramref name="arrived"/> to the first of <paramref name="nameAt"/>(0), (1), (2)… that nothing has. A name is
    /// passed over only when something is there now; any other refusal is about this file or this folder, so the
    /// same name is tried again for as long as <see cref="HeldRename.Waits"/> says, counted over the whole call.
    /// Never overwrites.
    /// </summary>
    /// <exception cref="FileDownloadException"><see cref="FileDownloadFailure.Kept"/>: the caller must not delete what arrived.</exception>
    /// <exception cref="OperationCanceledException">Cancelled while waiting; nothing was renamed.</exception>
    public static async Task<string> PlaceAsync(string arrived, string folder, Func<int, string> nameAt, Steps steps, CancellationToken ct)
    {
        var waited = 0;
        for (var i = 0; ;)
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(folder, nameAt(i));
            if (Path.Exists(target)) { i++; continue; }
            try
            {
                steps.Move(arrived, target);
                return target;
            }
            catch (Exception ex) when (HeldRename.MayPass(ex))
            {
                // Taken since it was looked at: the next name, at once.
                if (Path.Exists(target)) { i++; continue; }
                if (waited >= HeldRename.Waits.Count) throw Keep(arrived, folder, nameAt(0), steps, ex);
            }
            await steps.Wait(HeldRename.Waits[waited++], ct);
        }
    }

    /// <summary>
    /// Gives what arrived a name the user will know, if it can be renamed at all; it may be only the wanted name that is
    /// held. Otherwise it stays where it is, marked so that <see cref="LocalFileSaver"/> does not take it for a leftover.
    /// </summary>
    private static FileDownloadException Keep(string arrived, string folder, string name, Steps steps, Exception why)
    {
        var stem = Directory.Exists(arrived) ? "" : Path.GetFileNameWithoutExtension(name);
        // A folder has no extension, and ".bashrc" is nothing else.
        var ext = stem.Length == 0 ? "" : Path.GetExtension(name);
        var kept = Path.Combine(folder, $"{(stem.Length == 0 ? name : stem)} (downloaded {Guid.NewGuid().ToString("N")[..8]}){ext}");
        try
        {
            steps.Move(arrived, kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            kept = arrived;
            if (File.Exists(arrived)) LocalFileSaver.MarkKept(arrived);
        }
        DiagnosticLog.Log($"[FinishedDownload] a finished download could not be renamed and was kept: {why.GetType().Name} 0x{why.HResult:X8}");
        return FileDownloadException.Kept(name, kept, why);
    }

    /// <summary>
    /// A rename that fails when the target exists. Windows does that in one step. Elsewhere .NET looks first and then
    /// renames, so two downloads that finish together could both win; there the name is taken by creating it, which
    /// only one can do. Windows must not go that way: a scanner opens the new empty file and the rename onto it is refused.
    /// </summary>
    private static void MoveFileToNewName(string source, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(source, target, overwrite: false);
            return;
        }
        using (new FileStream(target, FileMode.CreateNew, FileAccess.Write)) { }
        try
        {
            File.Move(source, target, overwrite: true);
        }
        catch
        {
            LocalFileSaver.Remove(target);
            throw;
        }
    }
}
