using BeagleTerm.App.Transfers;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>Progress of a tree download: bytes and files placed so far against the host's estimate.</summary>
public sealed record TreeDownloadProgress(long BytesTransferred, long TotalBytes, int FilesTransferred, string? CurrentItem);

/// <summary>
/// An entry of the remote tree that was NOT written to this computer (or, for <c>changed</c>, not as one state of the
/// file), and why. Reported in the
/// completion summary; a download never fails for these.
/// </summary>
/// <param name="Path">The entry's path relative to the downloaded folder, with <c>/</c> separators.</param>
/// <param name="Reason">
/// <c>symlink</c> (a link in an SSH archive: never created on this computer), <c>hardlink</c> (a hard
/// link whose target is not a file of this download), <c>special</c> (a device, FIFO or sparse file),
/// <c>name</c> (a name this computer's file system cannot hold), <c>link-unsupported</c> (a link the
/// local or WSL copy could not recreate — on Windows, creating one needs Developer Mode),
/// <c>changed</c> (a file that changed while it was read: its copy is there and may hold parts of both states).
/// </param>
public sealed record TreeDownloadSkip(string Path, string Reason);

/// <summary>
/// The entries of a tree that were not written here: how many, and the first of them by name. A tree may hold any
/// number of them, so only a sample is kept.
/// </summary>
internal sealed class TreeDownloadSkips
{
    internal const int SampleSize = 1000;

    private readonly List<TreeDownloadSkip> _sample = [];

    public IReadOnlyList<TreeDownloadSkip> Sample => _sample;
    public long Total { get; private set; }
    public long SymbolicLinks { get; private set; }

    public void Add(string path, string reason)
    {
        Total++;
        if (reason == "symlink") SymbolicLinks++;
        if (_sample.Count < SampleSize) _sample.Add(new TreeDownloadSkip(path, reason));
    }

    public TreeDownloadResult Result(int files, long bytes, string method, int linksPreserved)
        => new(files, bytes, method, Sample, linksPreserved) { SkippedTotal = Total, SkippedSymbolicLinks = SymbolicLinks };
}

/// <summary>What a tree download did.</summary>
/// <param name="Method"><c>copy</c> (local), <c>rsync</c> / <c>cp</c> (inside the WSL distro), <c>tar-ssh</c>.</param>
/// <param name="Skipped">The first entries that were not written; <see cref="SkippedTotal"/> counts them all.</param>
/// <param name="LinksPreserved">Symbolic links recreated as links (local and WSL only).</param>
public sealed partial record TreeDownloadResult(
    int FilesTransferred, long TotalBytes, string Method,
    IReadOnlyList<TreeDownloadSkip> Skipped, int LinksPreserved)
{
    public long SkippedTotal { get; init; } = Skipped.Count;
    public long SkippedSymbolicLinks { get; init; } = Skipped.Count(s => s.Reason == "symlink");

    /// <summary>This result, also naming the files the host's tar saw change while it read them (its stderr).</summary>
    internal TreeDownloadResult WithChanged(string tarStderr)
    {
        var changed = ChangedAsRead().Matches(tarStderr).Select(m => new TreeDownloadSkip(m.Groups[1].Value, "changed")).ToList();
        if (changed.Count == 0) return this;
        return this with
        {
            // First, so a long list of links cannot push them out of what is shown.
            Skipped = [.. changed.Concat(Skipped).Take(TreeDownloadSkips.SampleSize)],
            SkippedTotal = SkippedTotal + changed.Count,
        };
    }

    [GeneratedRegex(@"^[^:\r\n]*tar: (?:\./)?(.+?): file changed as we read it\r?$", RegexOptions.Multiline)]
    private static partial Regex ChangedAsRead();
}

/// <summary>What the host says a folder holds before any byte moves: what the free space is checked against.</summary>
public readonly record struct TreeDownloadEstimate(long Bytes);

/// <summary>Why a tree download stopped. Each value has one fixed sentence (<see cref="TreeDownloadException"/>).</summary>
public enum TreeDownloadFailure
{
    NotFound,
    NotADirectory,
    FileSystemRoot,
    Overlap,
    NotEnoughSpace,
    UnsafeEntry,
    ReadFailed,
    HostFailed,
    Damaged,
    Unsupported,
}

/// <summary>
/// A tree download that stopped for a reason the user can act on. The message is composed HERE, by
/// the constructor, from the reason and integers — never from a host's output or a local path — so
/// <c>ErrorSanitizer</c> forwards it verbatim (AGENTS.md security requirement 3).
/// </summary>
public sealed class TreeDownloadException : IOException
{
    public TreeDownloadFailure Reason { get; }

    public TreeDownloadException(TreeDownloadFailure reason, long free = 0, long needed = 0, Exception? inner = null)
        : base(Compose(reason, free, needed), inner)
    {
        Reason = reason;
    }

    private static string Compose(TreeDownloadFailure reason, long free, long needed) => reason switch
    {
        TreeDownloadFailure.NotFound => "The folder was not found on the host",
        TreeDownloadFailure.NotADirectory => "That is a file, not a folder; use /download for a single file",
        TreeDownloadFailure.FileSystemRoot => "Choose a folder below the root of the file system",
        TreeDownloadFailure.Overlap => "The folder contains this computer's download location; choose a folder inside it",
        TreeDownloadFailure.NotEnoughSpace => $"Not enough free space on this computer: the folder needs about {DiskRoom.Describe(needed, free)}",
        TreeDownloadFailure.UnsafeEntry => "The host sent an entry that would land outside the download folder; the download was stopped and nothing was kept",
        TreeDownloadFailure.ReadFailed => "Some files in the folder could not be read on the host",
        TreeDownloadFailure.HostFailed => "The host could not send the folder",
        TreeDownloadFailure.Damaged => "The folder arrived incomplete or damaged; nothing was kept",
        TreeDownloadFailure.Unsupported => "This session cannot download folders",
        _ => "The folder could not be downloaded",
    };

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0
            ? $"{bytes} B"
            : value.ToString(value >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}

/// <summary>
/// Copies a folder from the host a session runs on into a staging directory on this computer.
///
/// <para>
/// The counterpart of <see cref="ITreeUploader"/>, implemented by each transport because the
/// efficient way to move a tree IS the transport: a local session copies; a WSL distro writes the
/// Windows disk through its own <c>/mnt</c> view, so <c>rsync -a</c> / <c>cp -a</c> runs entirely
/// inside the distro; an SSH host streams <c>tar czf -</c> over the connection the session already
/// holds, unpacked here by <see cref="SafeTarExtractor"/>. The handler that asks
/// (<c>TransferMessageHandler</c>) sees only this interface through <c>ISessionContext</c>.
/// </para>
/// <para>
/// The implementation fills <see cref="TreeDownloadTarget.StagingDir"/> with the folder's CONTENTS
/// and nothing else. Naming, the final rename and cleanup belong to <see cref="TreeDownloadStaging"/>,
/// so a failed or cancelled download leaves nothing behind whatever the transport.
/// </para>
/// </summary>
public interface ITreeDownloader
{
    Task<TreeDownloadResult> DownloadTreeAsync(
        string remotePath, TreeDownloadTarget target,
        IProgress<TreeDownloadProgress>? progress, CancellationToken ct);
}

/// <summary>
/// Where a tree download writes, and the one thing that bounds its size: the free space on that disk, asked before
/// anything is copied and again while it is. A folder of any size may be downloaded.
/// </summary>
public sealed class TreeDownloadTarget
{
    /// <summary>How much is written between two looks at the free space.</summary>
    internal const int RoomCheckEveryBytes = 16 * 1024 * 1024;

    private readonly DiskRoom _room;

    public TreeDownloadTarget(string stagingDir, Func<long>? freeSpace = null)
    {
        StagingDir = stagingDir;
        _room = new DiskRoom(stagingDir, freeSpace);
    }

    public string StagingDir { get; }

    /// <summary>The host's estimate, checked before anything is copied.</summary>
    public void Admit(TreeDownloadEstimate estimate) => EnsureRoomFor(estimate.Bytes);

    /// <summary>Throws when <paramref name="bytes"/> more would eat into the space this computer keeps free.</summary>
    public void EnsureRoomFor(long bytes)
    {
        if (!_room.HasRoomFor(bytes, out var free))
            throw new TreeDownloadException(TreeDownloadFailure.NotEnoughSpace, free, bytes);
    }

    /// <summary>The failure for a write that found the disk full.</summary>
    internal TreeDownloadException Full(long needed, Exception? inner = null)
        => new(TreeDownloadFailure.NotEnoughSpace, _room.Free, needed, inner);

    /// <summary>
    /// Writes at most <paramref name="length"/> bytes of <paramref name="input"/> through <paramref name="buffer"/>,
    /// looking at the free space as it goes, and returns how many there were. The bound is what keeps a file that
    /// grows as fast as it is read from never ending.
    /// </summary>
    internal async Task<long> CopyAsync(Stream input, string path, FileMode mode, long length, byte[] buffer,
        Action<int> onBytes, CancellationToken ct)
    {
        EnsureRoomFor(length);
        long copied = 0, checkedAt = 0;
        await using var output = new FileStream(path, mode, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
        while (copied < length)
        {
            var n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - copied)), ct);
            if (n == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            copied += n;
            onBytes(n);
            if (copied - checkedAt >= RoomCheckEveryBytes)
            {
                checkedAt = copied;
                EnsureRoomFor(length - copied);
            }
        }
        return copied;
    }
}

/// <summary>
/// The local half every transport shares: a hidden staging directory beside the destination, renamed
/// into place under the first free name once the whole tree has arrived, and deleted otherwise.
/// A download never merges into, or overwrites, a folder that is already there.
/// </summary>
public sealed class TreeDownloadStaging : IDisposable
{
    internal const string StagingPrefix = ".beagle-download-";

    /// <summary>The tree has its name, or was kept without one: either way it is the user's now.</summary>
    private bool _settled;

    private TreeDownloadStaging(string parentDir, string name, string stagingDir)
    {
        ParentDir = parentDir;
        Name = name;
        StagingDir = stagingDir;
    }

    public string ParentDir { get; }
    public string Name { get; }
    public string StagingDir { get; }

    /// <summary>
    /// Creates <c>&lt;parent&gt;/.beagle-download-&lt;guid&gt;</c>. On the same volume as the
    /// destination by construction, so the commit is a rename, never a copy.
    /// </summary>
    public static TreeDownloadStaging Begin(string parentDir, string remoteName)
    {
        Directory.CreateDirectory(parentDir);
        var name = LocalFolderName(remoteName, OperatingSystem.IsWindows());
        var staging = Path.Combine(parentDir, StagingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        return new TreeDownloadStaging(parentDir, name, staging);
    }

    /// <summary>
    /// Renames the staged tree to the first free name of <c>name</c>, <c>name (2)</c>, <c>name (3)</c>…
    /// and returns it. An existing folder of that name is never entered. A tree that arrived whole and
    /// cannot be renamed is kept, and the exception says where.
    /// </summary>
    internal async Task<string> CommitAsync(CancellationToken ct, FinishedDownload.Steps? steps = null)
    {
        try
        {
            var final = await FinishedDownload.PlaceAsync(StagingDir, ParentDir,
                i => FinishedDownload.FitName(Name, i == 0 ? "" : i < 10_000 ? $" ({i + 1})" : $" ({Guid.NewGuid():N})", ""),
                steps ?? FinishedDownload.Steps.ForFolder, ct);
            _settled = true;
            return final;
        }
        catch (FileDownloadException ex) when (ex.Reason == FileDownloadFailure.Kept)
        {
            _settled = true;
            throw;
        }
        catch (OperationCanceledException)
        {
            // Whatever held the rename up may refuse the delete too, and nothing looks for a staging directory later.
            await FinishedDownload.DiscardAsync(() => Directory.Delete(StagingDir, recursive: true), steps?.Wait);
            throw;
        }
    }

    /// <summary>Deletes the staging directory unless the tree was placed or kept. Never throws.</summary>
    public void Dispose()
    {
        if (_settled) return;
        try
        {
            // Recursive delete removes a symbolic link as a link; it never follows one.
            if (Directory.Exists(StagingDir)) Directory.Delete(StagingDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BeagleTerm.App.DiagnosticLog.Log($"[TreeDownload] could not remove staging directory: {ex.Message}");
        }
    }

    /// <summary>
    /// The name the downloaded folder gets here: the host's own name, with characters this file system
    /// cannot hold replaced by <c>_</c> (and, under Windows rules, a reserved device name or a trailing
    /// dot or space made safe).
    /// </summary>
    public static string LocalFolderName(string remoteName, bool windowsRules)
    {
        var sb = new StringBuilder(remoteName.Length);
        foreach (var ch in remoteName)
            sb.Append(ch == '/' || ch == '\0' || (windowsRules && (ch < 32 || "<>:\"|?*\\".Contains(ch))) ? '_' : ch);
        var name = sb.ToString();
        if (windowsRules)
        {
            name = name.TrimEnd('.', ' ');
            if (TarEntryPath.IsReservedWindowsName(name)) name = "_" + name;
        }
        return name is "" or "." or ".." ? "download" : name;
    }
}

/// <summary>
/// Decides what a tar entry name may become on this computer. Pure, so every rule is unit tested on
/// any OS: <paramref name="windowsRules"/> applies the Windows name rules wherever the test runs.
/// </summary>
public static class TarEntryPath
{
    public enum Verdict
    {
        /// <summary>A relative path under the root; <c>relative</c> holds it with <c>/</c> separators.</summary>
        Ok,
        /// <summary>The archive's root itself (<c>./</c>).</summary>
        Root,
        /// <summary>Absolute, <c>..</c>, a drive, a NUL: an attempt to leave the folder. Stops the download.</summary>
        Unsafe,
        /// <summary>A name this file system cannot hold. Skipped and reported.</summary>
        Unrepresentable,
    }

    public static Verdict Classify(string entryName, bool windowsRules, out string relative)
    {
        relative = "";
        if (string.IsNullOrEmpty(entryName)) return Verdict.Root;
        if (entryName.Contains('\0')) return Verdict.Unsafe;
        if (entryName[0] == '/') return Verdict.Unsafe;
        if (windowsRules && (entryName[0] == '\\' || (entryName.Length >= 2 && entryName[1] == ':')))
            return Verdict.Unsafe;

        var parts = new List<string>();
        var unrepresentable = false;
        foreach (var segment in entryName.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment == "..") return Verdict.Unsafe;
            if (windowsRules)
            {
                // A backslash is a separator to Windows: `a\..\..\x` would climb out. Refused outright.
                if (segment.Contains('\\')) return Verdict.Unsafe;
                if (!IsRepresentableOnWindows(segment)) unrepresentable = true;
            }
            parts.Add(segment);
        }
        if (parts.Count == 0) return Verdict.Root;
        relative = string.Join('/', parts);
        return unrepresentable ? Verdict.Unrepresentable : Verdict.Ok;
    }

    private static bool IsRepresentableOnWindows(string segment)
    {
        foreach (var ch in segment)
            if (ch < 32 || "<>:\"|?*".Contains(ch)) return false;
        // Windows drops a trailing dot or space, so `a.` would land on `a` — another entry's name.
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
        return !IsReservedWindowsName(segment);
    }

    internal static bool IsReservedWindowsName(string segment)
    {
        var stem = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
               || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9');
    }
}

/// <summary>
/// Unpacks a gzip tar from a host into a staging directory without trusting a single entry
/// (AGENTS.md security requirement 1, containment, applied to an archive):
/// <list type="bullet">
/// <item>absolute names, <c>..</c>, drive letters and backslash separators stop the download;</item>
/// <item>every path is resolved and must stay under the root, and no existing component under the root
/// may be a link (none is ever created, so one there is an attack);</item>
/// <item>symbolic links are never created — they are reported (<c>symlink</c>);</item>
/// <item>a hard link becomes a copy only when its target is a file this archive already placed here;
/// otherwise it is reported (<c>hardlink</c>);</item>
/// <item>devices, FIFOs and sparse files are never created (<c>special</c>);</item>
/// <item>free space is checked before each file and while it is written (<see cref="TreeDownloadTarget.CopyAsync"/>).</item>
/// </list>
/// It reads the stream once, in order, holding one 80 KB buffer and no list of what it placed: a tree of any size
/// streams through in constant memory.
/// </summary>
public static class SafeTarExtractor
{
    private const int ProgressEveryBytes = 256 * 1024;

    public static async Task<TreeDownloadResult> ExtractAsync(
        Stream gzipped, TreeDownloadTarget target, long estimatedBytes,
        IProgress<TreeDownloadProgress>? progress, CancellationToken ct,
        Action? onActivity = null, bool? windowsRules = null)
    {
        var windows = windowsRules ?? OperatingSystem.IsWindows();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.StagingDir));
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var skipped = new TreeDownloadSkips();
        long bytes = 0, lastReported = 0;
        var files = 0;
        var buffer = new byte[81920];

        async Task<long> WriteAsync(Stream input, string full, FileMode mode, long length, string rel)
            => await target.CopyAsync(input, full, mode, length, buffer, n =>
            {
                bytes += n;
                onActivity?.Invoke();
                if (bytes - lastReported < ProgressEveryBytes) return;
                lastReported = bytes;
                progress?.Report(new TreeDownloadProgress(bytes, Math.Max(bytes, estimatedBytes), files, rel));
            }, ct);

        try
        {
            await using var gzip = new GZipStream(gzipped, CompressionMode.Decompress, leaveOpen: true);
            await using var reader = new TarReader(gzip, leaveOpen: true);
            while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                onActivity?.Invoke();
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                    continue;

                var verdict = TarEntryPath.Classify(entry.Name, windows, out var rel);
                if (verdict == TarEntryPath.Verdict.Root) continue;
                if (verdict == TarEntryPath.Verdict.Unsafe) throw new TreeDownloadException(TreeDownloadFailure.UnsafeEntry);
                if (verdict == TarEntryPath.Verdict.Unrepresentable)
                {
                    skipped.Add(SafeLabel(entry.Name), "name");
                    continue;
                }

                var full = Contained(root, rootPrefix, rel, comparison);
                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        EnsureNoLinks(root, full);
                        if (File.Exists(full)) throw new TreeDownloadException(TreeDownloadFailure.UnsafeEntry);
                        Directory.CreateDirectory(full);
                        break;

                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    {
                        EnsureNoLinks(root, full);
                        if (Directory.Exists(full)) throw new TreeDownloadException(TreeDownloadFailure.UnsafeEntry);
                        target.EnsureRoomFor(entry.Length);
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        var copied = await WriteAsync(entry.DataStream ?? Stream.Null, full, FileMode.Create, entry.Length, rel);
                        // A stream that ends inside a file is a cut archive, not a short file.
                        if (copied != entry.Length) throw new TreeDownloadException(TreeDownloadFailure.Damaged);
                        TrySetTime(full, entry.ModificationTime);
                        files++;
                        break;
                    }

                    case TarEntryType.HardLink:
                    {
                        // A hard link inside the folder (GNU tar emits one for each extra name of a
                        // multiply-linked file) becomes a copy of a file this archive already placed.
                        // Its target is held to exactly the rules its own name is.
                        var linkVerdict = TarEntryPath.Classify(entry.LinkName, windows, out var linkRel);
                        var source = linkVerdict == TarEntryPath.Verdict.Ok ? Contained(root, rootPrefix, linkRel, comparison) : null;
                        if (source is not null && IsPlacedFile(root, source))
                        {
                            EnsureNoLinks(root, full);
                            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                                FileOptions.Asynchronous | FileOptions.SequentialScan);
                            await WriteAsync(input, full, FileMode.CreateNew, input.Length, rel);
                            files++;
                        }
                        else
                        {
                            skipped.Add(rel, "hardlink");
                        }
                        break;
                    }

                    case TarEntryType.SymbolicLink:
                        skipped.Add(rel, "symlink");
                        break;

                    default:
                        // Character/block devices, FIFOs, sparse files and anything newer: never created.
                        skipped.Add(rel, "special");
                        break;
                }
            }
        }
        catch (Exception ex) when (DiskRoom.IsDiskFull(ex))
        {
            throw target.Full(Math.Max(estimatedBytes, bytes), ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            throw new TreeDownloadException(TreeDownloadFailure.Damaged, inner: ex);
        }

        progress?.Report(new TreeDownloadProgress(bytes, Math.Max(bytes, estimatedBytes), files, null));
        return skipped.Result(files, bytes, "tar-ssh", 0);
    }

    /// <summary>
    /// Whether this archive placed a file at <paramref name="full"/>. The staging directory starts empty and holds only
    /// what the archive put there, so the disk itself is the record: no list grows with the tree.
    /// </summary>
    private static bool IsPlacedFile(string root, string full)
    {
        EnsureNoLinks(root, full);
        return File.Exists(full);
    }

    /// <summary>The full path of <paramref name="rel"/> under the root, or <see cref="TreeDownloadFailure.UnsafeEntry"/>.</summary>
    private static string Contained(string root, string rootPrefix, string rel, StringComparison comparison)
    {
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(rootPrefix, comparison))
            throw new TreeDownloadException(TreeDownloadFailure.UnsafeEntry);
        return full;
    }

    /// <summary>No existing component between the root and <paramref name="full"/> may be a link.</summary>
    private static void EnsureNoLinks(string root, string full)
    {
        var current = root;
        foreach (var part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (LocalTreeWalker.IsLink(current))
                throw new TreeDownloadException(TreeDownloadFailure.UnsafeEntry);
            if (!Directory.Exists(current)) return;
        }
    }

    private static string SafeLabel(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name) sb.Append(ch < 32 ? '?' : ch);
        return sb.ToString().TrimStart('.', '/');
    }

    private static void TrySetTime(string path, DateTimeOffset modified)
    {
        if (modified == default) return;
        try { File.SetLastWriteTimeUtc(path, modified.UtcDateTime); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
    }
}

/// <summary>
/// A recursive copy on this computer, for a local session. Symbolic links are recreated AS links
/// (same target text, never followed); where this computer refuses to create one (Windows without
/// Developer Mode) it is reported as <c>link-unsupported</c> instead of failing the download.
/// </summary>
public static class LocalTreeDownload
{
    public static async Task<TreeDownloadResult> CopyAsync(
        string sourceDir, TreeDownloadTarget target,
        IProgress<TreeDownloadProgress>? progress, CancellationToken ct)
    {
        if (!Directory.Exists(sourceDir))
            throw new TreeDownloadException(File.Exists(sourceDir) ? TreeDownloadFailure.NotADirectory : TreeDownloadFailure.NotFound);

        // The chosen root may itself be a link (the user picked it); everything under it is not followed.
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir));
        if (LocalTreeWalker.IsLink(source))
            source = new DirectoryInfo(source).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? source;
        if (Path.GetPathRoot(source) is { } fsRoot && string.Equals(Path.TrimEndingDirectorySeparator(fsRoot), source,
                StringComparison.OrdinalIgnoreCase))
            throw new TreeDownloadException(TreeDownloadFailure.FileSystemRoot);

        var staging = Path.GetFullPath(target.StagingDir);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (staging.StartsWith(source + Path.DirectorySeparatorChar, comparison))
            throw new TreeDownloadException(TreeDownloadFailure.Overlap);

        var estimate = await Task.Run(() => Measure(source, ct), ct);
        target.Admit(estimate);

        long bytes = 0, lastReported = 0;
        var files = 0;
        var links = 0;
        var skipped = new TreeDownloadSkips();
        var buffer = new byte[81920];
        try
        {
            foreach (var (path, kind) in Walk(source, ct))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(source, path);
                var dest = Path.Combine(target.StagingDir, rel);
                switch (kind)
                {
                    case EntryKind.Directory:
                        Directory.CreateDirectory(dest);
                        break;
                    case EntryKind.Link:
                        if (TryRecreateLink(path, dest)) links++;
                        else skipped.Add(rel.Replace('\\', '/'), "link-unsupported");
                        break;
                    case EntryKind.Special:
                        skipped.Add(rel, "special");
                        break;
                    default:
                    {
                        await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                         1, FileOptions.Asynchronous | FileOptions.SequentialScan))
                        {
                            var (length, written) = (input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
                            var copied = await target.CopyAsync(input, dest, FileMode.CreateNew, length, buffer, n =>
                            {
                                bytes += n;
                                if (bytes - lastReported < ProgressEveryBytes) return;
                                lastReported = bytes;
                                progress?.Report(new TreeDownloadProgress(bytes, Math.Max(bytes, estimate.Bytes), files, rel));
                            }, ct);
                            if (copied != length || input.Length != length || File.GetLastWriteTimeUtc(input.SafeFileHandle) != written)
                                skipped.Add(rel.Replace('\\', '/'), "changed");
                        }
                        try { File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(path)); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        files++;
                        progress?.Report(new TreeDownloadProgress(bytes, Math.Max(bytes, estimate.Bytes), files, rel));
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (DiskRoom.IsDiskFull(ex))
        {
            throw target.Full(Math.Max(estimate.Bytes, bytes), ex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new TreeDownloadException(TreeDownloadFailure.ReadFailed, inner: ex);
        }

        return skipped.Result(files, bytes, "copy", links);
    }

    private const int ProgressEveryBytes = 256 * 1024;

    /// <summary><c>Special</c>: a device, FIFO or socket. Reading one may never end, so none is ever opened.</summary>
    private enum EntryKind { File, Directory, Link, Special }

    /// <summary>Every entry under <paramref name="dir"/>, parents first; a link is yielded, never entered.</summary>
    private static IEnumerable<(string Path, EntryKind Kind)> Walk(string dir, CancellationToken ct)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            ct.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                yield return (entry, EntryKind.Link);
                continue;
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                yield return (entry, EntryKind.Directory);
                foreach (var child in Walk(entry, ct)) yield return child;
            }
            else
            {
                // On Windows the attributes above already tell a file from a device.
                var special = !OperatingSystem.IsWindows() && HostFileClassifier.Classify(entry) == HostFileKind.Other;
                yield return (entry, special ? EntryKind.Special : EntryKind.File);
            }
        }
    }

    internal static TreeDownloadEstimate Measure(string dir, CancellationToken ct)
    {
        long bytes = 0;
        foreach (var (path, kind) in Walk(dir, ct))
        {
            if (kind == EntryKind.File) bytes += new FileInfo(path).Length;
        }
        return new TreeDownloadEstimate(bytes);
    }

    private static bool TryRecreateLink(string link, string dest)
    {
        try
        {
            var info = (File.GetAttributes(link) & FileAttributes.Directory) != 0
                ? (FileSystemInfo)new DirectoryInfo(link) : new FileInfo(link);
            var linkTarget = info.LinkTarget;
            if (linkTarget is null) return false; // a reparse point that is not a link (e.g. a cloud placeholder)
            if (info is DirectoryInfo) Directory.CreateSymbolicLink(dest, linkTarget);
            else File.CreateSymbolicLink(dest, linkTarget);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>
/// What a host says about a folder before it is copied: whether it is there and a folder, and how
/// many bytes it holds — the input to <see cref="TreeDownloadTarget.Admit"/>. One POSIX
/// script for WSL and SSH alike; <c>du -sb</c> where the host has it (GNU, busybox), <c>du -sk</c>
/// otherwise (BSD, macOS), which rounds up to disk blocks — an estimate, as it only needs to be.
/// While it counts it says WAIT every ten seconds, so the caller's deadline on silence tells a folder that takes long to
/// count from a host that is gone.
/// </summary>
public static class TreeMeasureScript
{
    /// <param name="destinationExpression">
    /// A shell expression for the local staging directory as the HOST sees it (WSL: its <c>/mnt</c>
    /// path), to refuse a folder that contains it — <c>cp -a</c> into its own subtree never ends. Null
    /// when the host cannot see this computer's disk (SSH).
    /// </param>
    public static string Build(string remotePath, string? destinationExpression)
    {
        var sb = new StringBuilder();
        sb.Append("SRC=").Append(PosixShell.DirectoryExpression(remotePath)).Append("; ");
        sb.Append("if [ ! -e \"$SRC\" ]; then echo STATE=missing; exit 0; fi; ");
        sb.Append("if [ ! -d \"$SRC\" ]; then echo STATE=notdir; exit 0; fi; ");
        sb.Append("cd \"$SRC\" || { echo STATE=unreadable; exit 0; }; R=$(pwd -P); ");
        sb.Append("if [ \"$R\" = / ]; then echo STATE=root; exit 0; fi; ");
        if (destinationExpression is not null)
        {
            sb.Append("D=$(cd ").Append(destinationExpression).Append(" && pwd -P); ");
            sb.Append("case \"$D/\" in \"$R\"/*) echo STATE=overlap; exit 0;; esac; ");
        }
        sb.Append("echo STATE=ok; ");
        // The sleep must not hold stdout open after the script ends; a closed stdout ends the loop.
        sb.Append("( trap 'kill $S 2>/dev/null; exit' TERM; while :; do sleep 10 >/dev/null 2>&1 </dev/null & S=$!; wait $S; echo WAIT || exit; done ) 2>/dev/null & H=$!; ");
        sb.Append("if B=$(du -sb . 2>/dev/null); then echo \"BYTES=${B%%[!0-9]*}\"; ");
        sb.Append("else K=$(du -sk . 2>/dev/null); echo \"KBYTES=${K%%[!0-9]*}\"; fi; ");
        sb.Append("kill $H 2>/dev/null; exit 0");
        return sb.ToString();
    }

    /// <summary>The estimate, or the failure the host reported.</summary>
    public static TreeDownloadEstimate Parse(string stdout)
    {
        string? state = null;
        long bytes = 0;
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("STATE=", StringComparison.Ordinal)) state = line[6..];
            else if (line.StartsWith("BYTES=", StringComparison.Ordinal)) _ = long.TryParse(line[6..], out bytes);
            else if (line.StartsWith("KBYTES=", StringComparison.Ordinal) && long.TryParse(line[7..], out var kb)) bytes = kb * 1024;
        }
        return state switch
        {
            "ok" => new TreeDownloadEstimate(Math.Max(0, bytes)),
            "missing" => throw new TreeDownloadException(TreeDownloadFailure.NotFound),
            "notdir" => throw new TreeDownloadException(TreeDownloadFailure.NotADirectory),
            "root" => throw new TreeDownloadException(TreeDownloadFailure.FileSystemRoot),
            "overlap" => throw new TreeDownloadException(TreeDownloadFailure.Overlap),
            "unreadable" => throw new TreeDownloadException(TreeDownloadFailure.ReadFailed),
            _ => throw new TreeDownloadException(TreeDownloadFailure.HostFailed),
        };
    }
}

/// <summary>
/// The script a WSL distro runs to copy a folder onto the Windows disk: the staging directory's
/// Windows path is translated by the distro's own <c>wslpath</c> (never a hand-rolled <c>/mnt/c</c>
/// rewrite), then <c>rsync -a</c> when the distro has it and <c>cp -a</c> otherwise. Both keep a
/// symbolic link a link (drvfs creates it by WSL's own rules) and never follow one. Nothing crosses
/// the bridge but the script and its exit status. Pure, so it is testable without WSL.
/// </summary>
public static class WslTreeDownloadScript
{
    /// <summary>The staging directory as the distro sees it.</summary>
    public static string DestinationExpression(string windowsStagingDir)
        => "\"$(wslpath -u " + PosixShell.Quote(windowsStagingDir) + ")\"";

    public static string BuildMeasure(string remotePath, string windowsStagingDir)
        => TreeMeasureScript.Build(remotePath, DestinationExpression(windowsStagingDir));

    public static string BuildCopy(string remotePath, string windowsStagingDir)
    {
        var sb = new StringBuilder();
        sb.Append("set -e; SRC=").Append(PosixShell.DirectoryExpression(remotePath)).Append("; ");
        sb.Append("DST=$(wslpath -u ").Append(PosixShell.Quote(windowsStagingDir)).Append("); ");
        // The trailing `/` (rsync) and `/.` (cp) both mean "the folder's CONTENTS": the staging
        // directory IS the folder, renamed into place by the GUI once this exits 0.
        sb.Append("if command -v rsync >/dev/null 2>&1; then rsync -a \"$SRC/\" \"$DST/\"; M=rsync; ");
        sb.Append("else cp -a \"$SRC/.\" \"$DST/\"; M=cp; fi; ");
        sb.Append("echo \"METHOD=$M\"");
        return sb.ToString();
    }

    public static string ParseMethod(string stdout) => WslTreeUploadScript.ParseMethod(stdout);
}

/// <summary>
/// The commands an SSH host runs to send a folder: the shared measure script, then <c>tar czf -</c>
/// of the folder's contents to stdout. Wrapped in <c>sh -c</c> because sshd hands an exec to the
/// account's login shell, which need not be POSIX.
/// </summary>
public static class SshTreeDownloadCommand
{
    public static string BuildMeasure(string remotePath)
        => "sh -c " + PosixShell.Quote(TreeMeasureScript.Build(remotePath, null));

    /// <summary>
    /// <c>-C &lt;folder&gt; .</c> rather than <c>-C &lt;parent&gt; &lt;name&gt;</c>: entries are then
    /// relative to the folder itself, so the root needs no name and <c>/</c> or <c>~</c> need no parent.
    /// </summary>
    public static string BuildScript(string remotePath)
        => "SRC=" + PosixShell.DirectoryExpression(remotePath) + "; cd \"$SRC\" && exec tar czf - .";

    public static string Build(string remotePath) => "sh -c " + PosixShell.Quote(BuildScript(remotePath));
}

/// <summary>
/// Watches a staging directory fill while a copy that reports nothing (a WSL <c>rsync</c>) runs: its growth is the
/// progress, the proof that the copy is alive, and — with the free space — what stops it.
/// </summary>
internal static class StagingWatcher
{
    /// <summary>What a staging directory holds so far.</summary>
    internal readonly record struct Tally(int Files, long Bytes, int Links);

    /// <param name="onStop">Called once, with why the copy has to end; the watch then ends too.</param>
    /// <param name="silence">
    /// How long nothing may be added. Judged only on a finished count, so counting a large tree slowly is never taken
    /// for a copy that stopped (a count that fails has seen nothing grow); a single large file counts through its length.
    /// </param>
    public static async Task WatchAsync(TreeDownloadTarget target, long estimatedBytes,
        IProgress<TreeDownloadProgress>? progress, Action<Exception> onStop, TimeSpan interval, TimeSpan silence,
        TimeProvider time, CancellationToken ct)
    {
        var last = default(Tally);
        var lastGrowth = time.GetTimestamp();
        var delay = interval;
        try
        {
            while (true)
            {
                await Task.Delay(delay, time, ct).ConfigureAwait(false);
                // Before the count, which may take long: the disk must not fill during it.
                try { target.EnsureRoomFor(0); }
                catch (TreeDownloadException) { onStop(target.Full(Math.Max(estimatedBytes, last.Bytes))); return; }

                var started = time.GetTimestamp();
                // A count that failed (a file was renamed under it) saw nothing grow; the silence still runs.
                var now = last;
                try { now = await Task.Run(() => Measure(target.StagingDir, ct), ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

                if (now != last)
                {
                    last = now;
                    lastGrowth = time.GetTimestamp();
                    progress?.Report(new TreeDownloadProgress(now.Bytes, Math.Max(now.Bytes, estimatedBytes), now.Files, null));
                }
                else if (time.GetElapsedTime(lastGrowth) >= silence)
                {
                    onStop(new TimeoutException($"nothing was added for {silence.TotalSeconds:0}s"));
                    return;
                }
                // A tree that takes long to count is counted less often.
                var spent = time.GetElapsedTime(started) * 4;
                delay = spent < interval ? interval : spent > MaxInterval ? MaxInterval : spent;
            }
        }
        catch (OperationCanceledException) { }
    }

    private static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Counts <paramref name="dir"/> without following a link. An entry that is gone by the time it is looked at
    /// (rsync renames its temporary files) is not counted.
    /// </summary>
    internal static Tally Measure(string dir, CancellationToken ct)
    {
        var files = 0;
        var links = 0;
        long bytes = 0;
        var pending = new Stack<string>([dir]);
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) links++;
                        else if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                        else
                        {
                            bytes += new FileInfo(entry).Length;
                            files++;
                        }
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                }
            }
            catch (DirectoryNotFoundException) when (current != dir) { }
        }
        return new Tally(files, bytes, links);
    }
}
