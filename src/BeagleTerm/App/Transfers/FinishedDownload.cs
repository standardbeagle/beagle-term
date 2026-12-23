using System.Text;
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
    /// Never overwrites. Whatever goes wrong here except a cancel ends in <see cref="FileDownloadFailure.Kept"/>.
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
            catch (ReservedNameLeftException ex)
            {
                // The empty file at the target is ours. Reading it as "taken" would leave one after another, without end.
                throw KeepWhereItIs(arrived, nameAt(0), ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Somebody removed it: nothing is left to keep. A folder that cannot be reached (a network share that drops)
                // makes the file look missing too, and says nothing about it.
                var unreachable = !Directory.Exists(folder);
                if (!unreachable && ex is (FileNotFoundException or DirectoryNotFoundException) && !Path.Exists(arrived)) throw;
                // Taken since it was looked at: the next name, at once.
                if (Path.Exists(target)) { i++; continue; }
                if (!(unreachable || HeldRename.MayPass(ex)) || waited >= HeldRename.Waits.Count)
                    throw Keep(arrived, folder, nameAt(0), steps, ex);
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
        var kept = Path.Combine(folder,
            FitName(stem.Length == 0 ? name : stem, $" (downloaded {Guid.NewGuid().ToString("N")[..8]})", ext));
        try
        {
            steps.Move(arrived, kept);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return KeepWhereItIs(arrived, name, why);
        }
        return Kept(name, kept, why);
    }

    private static FileDownloadException KeepWhereItIs(string arrived, string name, Exception why)
    {
        if (File.Exists(arrived)) LocalFileSaver.MarkKept(arrived);
        return Kept(name, arrived, why);
    }

    private static FileDownloadException Kept(string name, string path, Exception why)
    {
        DiagnosticLog.Log($"[FinishedDownload] a finished download could not be renamed and was kept: {why.GetType().Name} 0x{why.HResult:X8}");
        return FileDownloadException.Kept(name, path, why);
    }

    /// <summary>
    /// Deletes what a cancelled or failed download left. The program that held the rename up also refuses a delete,
    /// so that is tried again over the same waits. Never throws.
    /// </summary>
    public static async Task DiscardAsync(Action delete, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                delete();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tries >= HeldRename.Waits.Count || !HeldRename.MayPass(ex))
                {
                    if (ex is not DirectoryNotFoundException)
                        DiagnosticLog.Log($"[FinishedDownload] could not remove an unfinished download: {ex.GetType().Name}");
                    return;
                }
            }
            await (wait ?? Task.Delay)(HeldRename.Waits[tries], CancellationToken.None);
        }
    }

    /// <summary>The longest name a file system here takes: 255 UTF-16 units on Windows, 255 bytes elsewhere.</summary>
    private const int MaxName = 255;

    /// <summary>
    /// <paramref name="stem"/> + <paramref name="suffix"/> + <paramref name="ext"/>, with the stem cut so the whole fits
    /// a file name. A download must not fail on its last step because " (1)" made the name too long.
    /// </summary>
    public static string FitName(string stem, string suffix, string ext)
    {
        if (Size(ext) > 32) (stem, ext) = (stem + ext, "");
        return Cut(stem, MaxName - Size(suffix) - Size(ext)) + suffix + ext;
    }

    /// <summary>The start of <paramref name="text"/> that takes at most <paramref name="max"/>, never half a character.</summary>
    internal static string Cut(string text, int max, bool? utf16 = null)
    {
        var size = 0;
        var end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            size += utf16 ?? OperatingSystem.IsWindows() ? rune.Utf16SequenceLength : rune.Utf8SequenceLength;
            if (size > max) return text[..end];
            end += rune.Utf16SequenceLength;
        }
        return text;
    }

    private static int Size(string s) => OperatingSystem.IsWindows() ? s.Length : Encoding.UTF8.GetByteCount(s);

    /// <summary>The name was reserved with an empty file, the rename onto it was refused, and so was removing that file.</summary>
    internal sealed class ReservedNameLeftException(Exception inner) : IOException(inner.Message, inner);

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
        catch (Exception refused)
        {
            try { File.Delete(target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ReservedNameLeftException(refused);
            }
            throw;
        }
    }
}
