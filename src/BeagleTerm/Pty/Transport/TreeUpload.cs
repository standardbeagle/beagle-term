using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace BeagleTerm.Pty.Transport;

/// <summary>Progress of a tree upload: bytes moved so far against the local inventory's total.</summary>
public sealed record TreeUploadProgress(long BytesTransferred, long TotalBytes, string? CurrentItem);

/// <summary>What an upload did: how many files landed, how many bytes, and by which mechanism.</summary>
/// <param name="Method">
/// <c>copy</c> (local file copy), <c>rsync</c> / <c>cp</c> (inside the WSL distro), <c>tar-ssh</c>
/// (a gzip tar streamed into <c>tar xzf -</c> over the SSH connection). Reported to the user so
/// "why was that slow" has an answer.
/// </param>
/// <param name="SkippedLinks">
/// Full paths of symlinks/reparse points found inside the dropped tree and left out of the
/// upload — never followed, never copied. A repo with <c>node_modules/.bin</c> symlinks used to
/// fail the whole drop; skipping them keeps the "never follow a link out of the dropped tree"
/// property without refusing everything else alongside it.
/// </param>
public sealed record TreeUploadResult(int FilesTransferred, long TotalBytes, string Method, IReadOnlyList<string> SkippedLinks);

/// <summary>
/// Moves files and directory trees from the GUI machine onto the host a session runs on.
///
/// <para>
/// Implemented by each transport because the efficient way to move a tree IS the transport:
/// a local session copies; a WSL distro can read the Windows filesystem through its own
/// <c>/mnt</c> view, so <c>rsync -a</c> runs entirely inside the distro; an SSH host cannot see
/// the local disk at all, so the tree is streamed as a gzip tar into <c>tar xzf -</c> on the
/// connection the session already holds — one stream, compressed, nothing installed on Windows.
/// The handler that asks (<c>TransferMessageHandler</c>) sees only this interface through
/// <c>ISessionContext</c>, which is what keeps it transport-blind.
/// </para>
/// </summary>
public interface ITreeUploader
{
    /// <summary>
    /// Places every path in <paramref name="localPaths"/> (files or directories on the GUI
    /// machine) inside <paramref name="remoteDir"/> on the host, keeping each item's own name.
    /// </summary>
    Task<TreeUploadResult> UploadTreeAsync(
        IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct);
}

/// <summary>
/// Lists a directory tree without ever descending into a symlink or reparse point — the entries
/// a tree upload must not follow out of the dropped tree. <see cref="Directory.EnumerateFileSystemEntries"/>
/// with <see cref="SearchOption.AllDirectories"/> recurses into a symlinked subdirectory before
/// yielding it (pre-order), so throwing or skipping ONE entry mid-enumeration does not stop that
/// recursion — a self-referential loop still walks forever. Walking one directory level at a time
/// and deciding whether to recurse ourselves is what actually stops at the link.
/// </summary>
public static class LocalTreeWalker
{
    public readonly record struct Node(string FullPath, bool IsDirectory);

    /// <summary>
    /// True when <paramref name="path"/> is itself a symlink / junction / reparse point (judged on
    /// the entry, not its target). A dropped ROOT that is a link must be skipped like any link
    /// inside the tree: <see cref="Walk"/> only vets the entries it enumerates, so a linked root
    /// would otherwise be walked as if it were the dropped tree.
    /// </summary>
    public static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    public static IEnumerable<Node> Walk(string dir, List<string> skippedLinks, CancellationToken ct)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            ct.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                skippedLinks.Add(entry);
                continue;
            }
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            yield return new Node(entry, isDirectory);
            if (isDirectory)
            {
                foreach (var child in Walk(entry, skippedLinks, ct))
                    yield return child;
            }
        }
    }
}

/// <summary>Counts what a set of local paths holds, so every transport reports the same total.</summary>
public static class LocalTreeInventory
{
    public static (int Files, long Bytes, IReadOnlyList<string> SkippedLinks) Measure(
        IEnumerable<string> localPaths, CancellationToken ct = default)
    {
        var files = 0;
        long bytes = 0;
        var skippedLinks = new List<string>();
        foreach (var path in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (LocalTreeWalker.IsLink(path))
            {
                skippedLinks.Add(path);
                continue;
            }
            if (Directory.Exists(path))
            {
                foreach (var node in LocalTreeWalker.Walk(path, skippedLinks, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (node.IsDirectory) continue;
                    files++;
                    bytes += new FileInfo(node.FullPath).Length;
                }
            }
            else if (File.Exists(path))
            {
                files++;
                bytes += new FileInfo(path).Length;
            }
        }
        return (files, bytes, skippedLinks);
    }
}

/// <summary>Recursive copy on the local machine, with per-file progress.</summary>
public static class LocalTreeCopy
{
    public static async Task<TreeUploadResult> CopyAsync(
        IReadOnlyList<string> localPaths, string destinationDir,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sources = localPaths.Select(ResolveCopyPath).ToArray();
        var destination = ResolveCopyPath(destinationDir);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Validate the entire batch before creating anything: an earlier target can alter a later source.
        foreach (var source in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            var target = ResolveCopyPath(Path.Combine(destination,
                Path.GetFileName(Path.TrimEndingDirectorySeparator(source))));
            foreach (var input in sources)
            {
                if (string.Equals(target, input, comparison) ||
                    target.StartsWith(Path.EndsInDirectorySeparator(input) ? input : input + Path.DirectorySeparatorChar, comparison) ||
                    input.StartsWith(Path.EndsInDirectorySeparator(target) ? target : target + Path.DirectorySeparatorChar, comparison))
                    throw new IOException("Source and destination paths overlap");
            }
        }
        var (_, total, _) = LocalTreeInventory.Measure(localPaths, ct);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destinationDir);
        long moved = 0;
        var files = 0;
        var skippedLinks = new List<string>();

        foreach (var source in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
            var target = Path.Combine(destinationDir, name);

            if (LocalTreeWalker.IsLink(source))
            {
                skippedLinks.Add(source);
                continue;
            }
            // Every path written below is vetted against links already sitting in the destination:
            // File.Create / CreateDirectory follow an existing symlink or junction, so a link at
            // `<dest>/<name>` (or any level under it) would redirect the copy outside the chosen directory.
            EnsureNoDestinationLinks(destinationDir, target);

            if (Directory.Exists(source))
            {
                Directory.CreateDirectory(target);
                // LocalTreeWalker, not Directory.Enumerate*(AllDirectories): the latter recurses
                // into a symlinked subdirectory before we ever see it, so a self-referential link
                // (or one that escapes the dropped tree) is never actually skipped, just followed.
                foreach (var node in LocalTreeWalker.Walk(source, skippedLinks, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(source, node.FullPath);
                    EnsureNoDestinationLinks(target, Path.Combine(target, rel));
                    if (node.IsDirectory)
                    {
                        Directory.CreateDirectory(Path.Combine(target, rel));
                        continue;
                    }
                    moved += await CopyFileAsync(node.FullPath, Path.Combine(target, rel), ct);
                    files++;
                    progress?.Report(new TreeUploadProgress(moved, total, rel));
                }
            }
            else if (File.Exists(source))
            {
                moved += await CopyFileAsync(source, target, ct);
                files++;
                progress?.Report(new TreeUploadProgress(moved, total, name));
            }
            else
            {
                throw new FileNotFoundException("Dropped item no longer exists", source);
            }
        }

        return new TreeUploadResult(files, moved, "copy", skippedLinks);
    }

    /// <summary>
    /// Throws when any existing component of <paramref name="path"/> below <paramref name="root"/>
    /// is a symlink / junction / reparse point. <paramref name="root"/> itself is the user's chosen
    /// directory and may legitimately be (or sit behind) a link; everything created under it must not be.
    /// </summary>
    private static void EnsureNoDestinationLinks(string root, string path)
    {
        var current = root;
        foreach (var part in Path.GetRelativePath(root, path)
                     .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current) && !LocalTreeWalker.IsLink(current))
                return; // nothing here yet: it will be created as a real entry
            if (LocalTreeWalker.IsLink(current))
                throw new IOException("Destination contains a symbolic link or junction; refusing to write through it");
        }
    }

    private static string ResolveCopyPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var resolved = root;
        foreach (var part in fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, part);
            FileSystemInfo info = Directory.Exists(resolved) ? new DirectoryInfo(resolved) : new FileInfo(resolved);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                resolved = info.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static async Task<long> CopyFileAsync(string source, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using var input = File.OpenRead(source);
        await using var output = File.Create(target);
        await input.CopyToAsync(output, ct);
        return output.Length;
    }
}

/// <summary>
/// Writes a set of local paths as one gzip tar to a stream — the shape every Unix host can
/// unpack with <c>tar xzf -</c>. Directories are walked here, on the machine that can see
/// them; entry names are relative to the drop, so each item lands under its own name.
/// </summary>
public static class TarTreeStreamer
{
    public static async Task<TreeUploadResult> WriteAsync(
        IReadOnlyList<string> localPaths, Stream destination,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct)
    {
        var (_, total, _) = LocalTreeInventory.Measure(localPaths, ct);
        var counting = new CountingStream(destination, total, progress);
        var files = 0;
        var skippedLinks = new List<string>();

        await using (var gzip = new GZipStream(counting, CompressionLevel.Fastest, leaveOpen: true))
        await using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var source in localPaths)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
                if (LocalTreeWalker.IsLink(source))
                {
                    skippedLinks.Add(source);
                    continue;
                }
                if (Directory.Exists(source))
                {
                    await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name + "/"), ct);
                    // LocalTreeWalker: never descend into a symlinked subdirectory (see its
                    // remarks) rather than Directory.Enumerate*(AllDirectories), which already
                    // recurses into one before this loop can decide to skip it.
                    foreach (var node in LocalTreeWalker.Walk(source, skippedLinks, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = ToTarPath(name, Path.GetRelativePath(source, node.FullPath));
                        if (node.IsDirectory)
                        {
                            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, rel + "/"), ct);
                            continue;
                        }
                        counting.CurrentItem = rel;
                        await tar.WriteEntryAsync(node.FullPath, rel, ct);
                        files++;
                    }
                }
                else if (File.Exists(source))
                {
                    counting.CurrentItem = name;
                    await tar.WriteEntryAsync(source, name, ct);
                    files++;
                }
                else
                {
                    throw new FileNotFoundException("Dropped item no longer exists", source);
                }
            }
        }

        await destination.FlushAsync(ct);
        return new TreeUploadResult(files, total, "tar-ssh", skippedLinks);
    }

    private static string ToTarPath(string root, string relative)
        => root + "/" + relative.Replace('\\', '/');

    /// <summary>Reports bytes as they pass into the compressor — the uncompressed tar, which tracks file bytes.</summary>
    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _total;
        private readonly IProgress<TreeUploadProgress>? _progress;
        private long _written;
        private long _lastReported;
        public string? CurrentItem { get; set; }

        public CountingStream(Stream inner, long total, IProgress<TreeUploadProgress>? progress)
        {
            _inner = inner; _total = total; _progress = progress;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            Count(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await _inner.WriteAsync(buffer, ct);
            Count(buffer.Length);
        }

        private void Count(int n)
        {
            _written += n;
            // Report per 256 KB rather than per write: a tree of small files would otherwise
            // send a progress message per header.
            if (_written - _lastReported >= 256 * 1024)
            {
                _lastReported = _written;
                _progress?.Report(new TreeUploadProgress(Math.Min(_written, _total), _total, CurrentItem));
            }
        }
    }
}

/// <summary>Quoting for the POSIX shells the WSL and SSH scripts run in.</summary>
public static class PosixShell
{
    /// <summary>Single-quotes a value so the shell takes it literally, however odd its characters.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>
    /// A destination directory expression: <c>~</c> and <c>~/x</c> expand through <c>$HOME</c>
    /// (a quoted tilde would be a literal directory named <c>~</c>); anything else is quoted whole.
    /// </summary>
    public static string DirectoryExpression(string dir)
    {
        if (dir == "~") return "\"$HOME\"";
        if (dir.StartsWith("~/", StringComparison.Ordinal)) return "\"$HOME\"/" + Quote(dir[2..]);
        return Quote(dir);
    }
}

/// <summary>
/// The script a WSL distro runs to place dropped items: the Windows path is translated by the
/// distro's own <c>wslpath</c> (never a hand-rolled <c>/mnt/c</c> rewrite), then <c>rsync -a</c>
/// when the distro has it, <c>cp -a</c> otherwise. Pure, so it is unit-testable without WSL.
/// </summary>
public static class WslTreeUploadScript
{
    public static string Build(IReadOnlyList<string> windowsPaths, string remoteDir)
    {
        var sb = new StringBuilder();
        sb.Append("set -e; DST=").Append(PosixShell.DirectoryExpression(remoteDir)).Append("; mkdir -p \"$DST\"; ");
        sb.Append("if command -v rsync >/dev/null 2>&1; then M=rsync; else M=cp; fi; ");
        foreach (var path in windowsPaths)
        {
            sb.Append("SRC=$(wslpath -u ").Append(PosixShell.Quote(path)).Append("); ");
            sb.Append("if [ \"$M\" = rsync ]; then rsync -a \"$SRC\" \"$DST/\"; else cp -a \"$SRC\" \"$DST/\"; fi; ");
        }
        sb.Append("echo \"METHOD=$M\"");
        return sb.ToString();
    }

    /// <summary>The method the script reported, from its stdout.</summary>
    public static string ParseMethod(string stdout)
    {
        var idx = stdout.LastIndexOf("METHOD=", StringComparison.Ordinal);
        return idx < 0 ? "wsl" : stdout[(idx + 7)..].Trim();
    }
}

/// <summary>The command an SSH host runs to receive a streamed tree.</summary>
public static class SshTreeUploadCommand
{
    public static string Build(string remoteDir)
    {
        var dst = PosixShell.DirectoryExpression(remoteDir);
        return $"mkdir -p {dst} && tar xzf - -C {dst}";
    }
}
