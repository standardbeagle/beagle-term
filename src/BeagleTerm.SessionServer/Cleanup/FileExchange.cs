namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>
/// Gives a finished new file the name of a transcript, which a session may write to at any moment, so that no line is lost: the old
/// file keeps a second name beside it until a later look has taken over what was still written to it. What a server that ended leaves
/// is told from the names alone (<see cref="Finish"/>). Model: tests/Statewalk/models/disk-cleanup.kdl.
/// </summary>
internal static class FileExchange
{
    internal static string NewName(string path, string id) => $"{path}.{id}.cleanup-new";
    internal static string OldName(string path, string id) => $"{path}.{id}.cleanup-old";

    /// <summary>The new file, which is at <see cref="NewName"/>, takes the name of <paramref name="path"/>.</summary>
    /// <param name="before">What the transcript was when it was read.</param>
    /// <returns>Null, or why it was not done.</returns>
    public static string? Swap(string path, string id, FileFacts before)
    {
        var (fresh, old) = (NewName(path, id), OldName(path, id));
        var to = new FileInfo(fresh).Length;
        FileFacts.Link(path, old);
        if (FileFacts.Of(path) is not { } now || !now.SameAs(before))
        {
            File.Delete(old);
            return "it was written to meanwhile";
        }
        File.Move(fresh, path, overwrite: true);
        FileFacts.SyncFolder(Path.GetDirectoryName(path)!);
        Carry(old, path, new ExchangedBytes(before.Size, to), wholeLines: true);
        return null;
    }

    /// <summary>
    /// Settles an exchange: what was written to the old file is carried over. The old file stays, for <see cref="Forget"/> once the
    /// record says that it is finished.
    /// </summary>
    /// <returns>False when it had not come to the exchange, and the transcript is as it was.</returns>
    public static bool Finish(string path, string id, ExchangedBytes? bytes)
    {
        var old = OldName(path, id);
        if (FileFacts.Of(old) is not { } kept) return false;
        // An exchange never leaves the name free: somebody removed the transcript since. It stays removed, and its original is kept.
        if (FileFacts.Of(path) is not { } now) return true;
        if ((now.Inode, now.Device) == (kept.Inode, kept.Device) || bytes is null) return false;
        Carry(old, path, bytes, wholeLines: false);
        return true;
    }

    /// <summary>Removes the names an exchange made.</summary>
    public static void Forget(string path, string id)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path))) return;
        File.Delete(NewName(path, id));
        File.Delete(OldName(path, id));
    }

    /// <summary>
    /// Appends to <paramref name="path"/> what the old file got after it was read, without the lines that were taken over before.
    /// </summary>
    /// <param name="wholeLines">Leaves a line somebody is in the middle of writing for the next time.</param>
    private static void Carry(string old, string path, ExchangedBytes bytes, bool wholeLines)
    {
        var late = ReadFrom(old, bytes.From);
        if (wholeLines) late = late[..(late.AsSpan().LastIndexOf((byte)'\n') + 1)];
        if (late.Length == 0) return;
        var since = ReadFrom(path, bytes.To);
        // As many of the first lines as are there already, one after the other.
        var known = late.Length;
        while (known > 0 && since.AsSpan().IndexOf(late.AsSpan(0, known)) < 0) known = late.AsSpan(0, known - 1).LastIndexOf((byte)'\n') + 1;
        if (known == late.Length) return;
        // Only ever at the end: a session may be writing too.
        using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        var middle = since.Length > 0 && since[^1] != (byte)'\n';
        file.Write([.. middle ? "\n"u8 : default, .. late.AsSpan(known)]);
        file.Flush(flushToDisk: true);
    }

    internal static byte[] ReadFrom(string path, long from)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length <= from) return [];
        file.Position = from;
        using var rest = new MemoryStream();
        file.CopyTo(rest);
        return rest.ToArray();
    }
}
