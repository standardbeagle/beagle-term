namespace BeagleTerm.Utilities;

/// <summary>
/// A folder that holds this build's own copy of a program: the session server's image, the PTY host, the runspace host.
///
/// <para>
/// The copy is made beside its place and renamed into it, so the place either holds a whole copy or none. Windows refuses to rename
/// a folder while any program has a file in it open, and a virus scanner or an indexer opens what was just written: the first start
/// after an install or an update could lose its copy that way. So a refused rename is tried again for a moment
/// (<see cref="HeldRename"/>), and when it stays refused the files are copied into the final folder itself, which needs no rename.
/// </para>
///
/// <para>
/// A folder filled in place can be found half written: the app was killed. So only a folder with <see cref="DoneMarker"/> in it
/// counts as a copy (<see cref="IsWhole"/>), and the marker is written last on both ways. A folder without one, half written or made
/// by a build from before markers, is completed: what is there and equal stays, so a program that runs from it is not disturbed. One process fills a folder at a time (<see cref="FillingLock"/>). Model: program-copy.kdl.
/// </para>
/// </summary>
public static class ProgramCopy
{
    /// <summary>Written last: the folder that has it is a whole copy.</summary>
    public const string DoneMarker = ".copy-complete";
    /// <summary>Held open by the process that is filling the folder in place. The file itself stays behind and means nothing.</summary>
    public const string FillingLock = ".copy-filling";

    /// <summary>How often a refused rename is tried again, 1.6 s in all: the way without a rename is there, and a window may be waiting.</summary>
    internal const int RenameRetries = 6;
    /// <summary>How long another process that fills the same folder is waited for, in seconds.</summary>
    internal const int FillingWaitSeconds = 20;

    /// <summary>What a test replaces to have a step refused at a chosen moment.</summary>
    public sealed record Steps(Action<string, string> Rename, Action<TimeSpan> Sleep)
    {
        public static Steps Real { get; } = new(Directory.Move, Thread.Sleep);
        /// <summary>After each file copied into the final folder, with its relative name.</summary>
        internal Action<string>? Filled { get; init; }
    }

    /// <summary>A file this class keeps in a copy. When a copy is itself the source of another one, these are not part of the program.</summary>
    public static bool IsOwnFile(string relative) => relative is DoneMarker or FillingLock;

    /// <summary>Whether <paramref name="dir"/> holds a whole copy of the program <paramref name="entry"/>.</summary>
    public static bool IsWhole(string dir, string entry) => File.Exists(Path.Combine(dir, DoneMarker)) && File.Exists(Path.Combine(dir, entry));

    /// <summary>Whether a process is filling <paramref name="dir"/> right now, so that a sweep leaves it alone.</summary>
    public static bool IsBeingFilled(string dir)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(dir, FillingLock), FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Makes <paramref name="target"/> a whole copy of <paramref name="files"/> (relative names) of <paramref name="source"/>, unless
    /// it is one already. Throws when it cannot; the place then holds no marked copy, and the next call starts over.
    /// </summary>
    /// <param name="entry">The program's own file, copied last when the folder is filled in place: builds from before
    /// <see cref="DoneMarker"/> take a folder that has it for a whole copy.</param>
    /// <param name="staging">A new folder beside <paramref name="target"/>; it is gone afterwards, unless a file in it is still held open.</param>
    /// <param name="notes">Files with this text, added to the copy.</param>
    public static void Make(string source, IReadOnlyList<string> files, string entry, string target, string staging,
        Action<string>? log = null, IReadOnlyDictionary<string, string>? notes = null, Steps? steps = null)
    {
        steps ??= Steps.Real;
        if (IsWhole(target, entry)) return;
        // A folder that is there and not whole cannot be renamed over: it is completed where it is.
        if (!Directory.Exists(target) && Renamed(source, files, entry, target, staging, log, notes, steps)) return;
        try
        {
            Fill(source, [.. files.Where(f => !Same(f, entry)), .. files.Where(f => Same(f, entry))], entry, target, log, notes, steps);
        }
        finally { RemoveStaging(staging, log); } // whoever held it open has often let go by now

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static void RemoveStaging(string staging, Action<string>? log)
    {
        try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log?.Invoke($"program copy: could not remove {staging} yet: {ex.Message}"); }
    }

    /// <summary>The usual way. False when Windows kept refusing the rename; any other failure is thrown.</summary>
    private static bool Renamed(string source, IReadOnlyList<string> files, string entry, string target, string staging,
        Action<string>? log, IReadOnlyDictionary<string, string>? notes, Steps steps)
    {
        try
        {
            foreach (var rel in files) CopyTo(Path.Combine(source, rel), Path.Combine(staging, rel));
            Finish(source, files, staging, notes);
            try
            {
                HeldRename.Run(() => { if (!IsWhole(target, entry)) steps.Rename(staging, target); }, steps.Sleep, RenameRetries);
                return true;
            }
            catch (Exception ex) when (HeldRename.MayPass(ex))
            {
                log?.Invoke($"program copy: Windows would not rename the new folder to {target} ({ex.GetType().Name}: {ex.Message}); " +
                    "another program, often a virus scanner, has a file in it open. Copying into the final folder instead");
                return false;
            }
        }
        finally { RemoveStaging(staging, log); }
    }

    private static void Fill(string source, IReadOnlyList<string> files, string entry, string target, Action<string>? log,
        IReadOnlyDictionary<string, string>? notes, Steps steps)
    {
        Directory.CreateDirectory(target);
        using var filling = TakeFilling(target, steps);
        if (IsWhole(target, entry)) return; // the process that held it finished the copy
        var written = new List<string>();
        try
        {
            foreach (var rel in files)
            {
                var (from, to) = (Path.Combine(source, rel), Path.Combine(target, rel));
                HeldRename.Run(() =>
                {
                    if (HasSameBytes(from, to)) return;
                    written.Add(to);
                    CopyTo(from, to);
                }, steps.Sleep);
                steps.Filled?.Invoke(rel);
            }
            HeldRename.Run(() => Finish(source, files, target, notes), steps.Sleep);
        }
        catch
        {
            // Nothing half done stays on a disk that may be full. What was there before stays: a program may run from it.
            foreach (var path in written)
                try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        log?.Invoke($"program copy: {target} is complete ({written.Count} of {files.Count} files copied into it)");
    }

    private static FileStream TakeFilling(string target, Steps steps)
    {
        for (var waited = 0; ; waited++)
        {
            try { return new FileStream(Path.Combine(target, FillingLock), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1); }
            catch (Exception ex) when (waited < FillingWaitSeconds && HeldRename.MayPass(ex)) { steps.Sleep(TimeSpan.FromSeconds(1)); }
        }
    }

    /// <summary>Adds the notes, looks that every file is there in full (a sweep may have taken some away), and marks the copy.</summary>
    private static void Finish(string source, IReadOnlyList<string> files, string dir, IReadOnlyDictionary<string, string>? notes)
    {
        foreach (var (name, text) in notes ?? new Dictionary<string, string>()) File.WriteAllText(Path.Combine(dir, name), text);
        foreach (var rel in files)
        {
            var copy = new FileInfo(Path.Combine(dir, rel));
            if (!copy.Exists || copy.Length != new FileInfo(Path.Combine(source, rel)).Length)
                throw new IOException($"the copy in {dir} is incomplete: {rel}");
        }
        File.WriteAllText(Path.Combine(dir, DoneMarker), "");
    }

    private static void CopyTo(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to, overwrite: true); // with its write time, and its mode on Unix
    }

    private static bool HasSameBytes(string from, string to)
    {
        if (!File.Exists(to) || new FileInfo(to).Length != new FileInfo(from).Length) return false;
        using var a = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var b = new FileStream(to, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> x = new byte[81920], y = new byte[81920];
        while (true)
        {
            var n = a.ReadAtLeast(x, x.Length, throwOnEndOfStream: false);
            if (n != b.ReadAtLeast(y, y.Length, throwOnEndOfStream: false) || !x[..n].SequenceEqual(y[..n])) return false;
            if (n < x.Length) return true;
        }
    }
}
