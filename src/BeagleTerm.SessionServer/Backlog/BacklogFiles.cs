using System.Text;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>A file the user attached to an item, where its agents read it.</summary>
/// <param name="Type">The media type the window gave, or null.</param>
internal sealed record BacklogFile(string Name, string Path, long Bytes, string? Type);

/// <summary>
/// The files attached to the items of the backlog (docs/design/file-transfer.md, section 11), a folder for each item. They come as uploads
/// (<c>paste.file*</c>) begun for <see cref="UploadKey"/>, whose own folder is cleared by age; an item can wait for longer than that, so
/// here they stay as long as it is listed. A daemon that dies between taking the files and saving the item leaves a folder without an
/// item, which <see cref="Sweep"/> takes away later.
/// </summary>
internal sealed class BacklogFiles(string root, TimeProvider? time = null)
{
    /// <summary>What an upload for a new item is for.</summary>
    internal const string UploadKey = "backlog:add";

    /// <summary>How long a folder without an item stays: the agent of one that was removed may still run, or be resumed, and read in it.</summary>
    internal static readonly TimeSpan OrphanKept = PasteRpcHandler.FileRetention;

    private readonly string _root = Path.GetFullPath(root);
    private DateTimeOffset _swept = DateTimeOffset.MinValue;

    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    /// <summary>Moves uploads into the item's folder. All of them or none: what was moved is put back before this throws.</summary>
    public IReadOnlyList<BacklogFile> Take(string itemId, IReadOnlyList<AnswerFile> uploads)
    {
        if (uploads.Count == 0) return [];
        var folder = FolderOf(itemId) ?? throw new ArgumentException("not an item's id", nameof(itemId));
        var taken = new List<BacklogFile>();
        try
        {
            PrivateDirectory.Ensure(_root);
            PrivateDirectory.Ensure(folder);
            foreach (var upload in uploads)
            {
                var name = FreeName(PasteRpcHandler.SafeName(upload.Name), taken);
                var path = Path.Combine(folder, name);
                Move(upload.Path, path);
                taken.Add(new BacklogFile(name, path, upload.Size, upload.Type));
            }
            return taken;
        }
        catch
        {
            PutBack(itemId, taken, uploads);
            throw;
        }
    }

    /// <summary>The item was not added: its files are the uploads they were.</summary>
    public void PutBack(string itemId, IReadOnlyList<BacklogFile> taken, IReadOnlyList<AnswerFile> uploads)
    {
        for (var i = 0; i < taken.Count; i++)
        {
            try { Move(taken[i].Path, uploads[i].Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"backlog: an attached file could not be put back ({ex.GetType().Name})");
            }
        }
        // Not what could not be put back: the sweep takes that.
        if (FolderOf(itemId) is { } folder) TryDelete(folder, recursive: false);
    }

    /// <summary>The item is gone, and its files with it.</summary>
    /// <param name="inUse">An agent was told of them: they stay for <see cref="OrphanKept"/> from now.</param>
    public void Drop(string itemId, bool inUse)
    {
        if (FolderOf(itemId) is not { } folder || !Directory.Exists(folder)) return;
        if (!inUse)
        {
            TryDelete(folder, recursive: true);
            return;
        }
        try { Directory.SetLastWriteTimeUtc(folder, Now.UtcDateTime); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"backlog: a folder of attached files could not be marked ({ex.GetType().Name})");
        }
    }

    /// <summary>Takes away what no item has any more, at most once a day.</summary>
    /// <param name="has">Whether the backlog has the item. Asked only by a daemon that can read its backlog.</param>
    public void Sweep(Func<string, bool> has)
    {
        if (Now - _swept < PasteRpcHandler.SweepEvery) return;
        _swept = Now;
        try
        {
            if (!Directory.Exists(_root)) return;
            foreach (var folder in Directory.EnumerateDirectories(_root))
            {
                var id = Path.GetFileName(folder);
                if (FolderOf(id) is null || has(id) || Now.UtcDateTime - Directory.GetLastWriteTimeUtc(folder) < OrphanKept) continue;
                TryDelete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"backlog: the attached files could not be looked through ({ex.GetType().Name})");
        }
    }

    /// <summary>What an item's agent is told of its files, after its task; without a task they are the task.</summary>
    internal static string Note(BacklogItem item)
    {
        if (item.Files is not { Count: > 0 } files) return "";
        var said = AnswerFiles.Lines([.. files.Select(f => new AnswerFile(f.Path, f.Name, f.Bytes, f.Type, null))]);
        return string.IsNullOrWhiteSpace(item.Prompt) ? "Your task is in the attached files. Read them first.\n\n" + said : "\n\n" + said;
    }

    /// <summary>The folder of an item, or null when that is no id this daemon gives: it becomes part of a path.</summary>
    private string? FolderOf(string itemId) =>
        itemId.StartsWith("bl_", StringComparison.Ordinal) && itemId.Length is > 3 and <= 64 && itemId.AsSpan(3).IndexOfAnyExcept(IdChars) < 0
            ? Path.Combine(_root, itemId) : null;

    private static readonly System.Buffers.SearchValues<char> IdChars = System.Buffers.SearchValues.Create("0123456789abcdef");

    /// <summary>Two files of one name are told apart by a number. Without regard to case: some disks have none.</summary>
    private static string FreeName(string name, List<BacklogFile> taken)
    {
        var (stem, extension) = (Path.GetFileNameWithoutExtension(name), Path.GetExtension(name));
        for (var (n, free) = (2, name); ; n++)
        {
            if (taken.All(t => !string.Equals(t.Name, free, StringComparison.OrdinalIgnoreCase))) return free;
            free = new StringBuilder(stem).Append('-').Append(n).Append(extension).ToString();
        }
    }

    private static void Move(string from, string to) =>
        SharedFile.Retry(() => { File.Move(from, to, overwrite: false); return true; }, renameOrDelete: true);

    private static void TryDelete(string folder, bool recursive)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"backlog: a folder of attached files stays for now ({ex.GetType().Name})");
        }
    }
}
