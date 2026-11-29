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

    /// <summary>
    /// Copies into a sibling temp file and renames it over <paramref name="target"/>. Writing the
    /// target directly (<c>File.Create</c>) truncates whatever was there before the first byte is
    /// copied, so a cancelled or failed upload destroyed the file it was meant to replace and left
    /// a partial one in its place. The rename is the only moment the target changes.
    /// </summary>
    internal static async Task<long> CopyFileAsync(string source, string target, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            long length;
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, ct);
                length = output.Length;
            }
            File.Move(temp, target, overwrite: true);
            return length;
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}

/// <summary>
/// Writes a set of local paths as one gzip tar to a stream — the shape every Unix host can
/// unpack with <c>tar xzf -</c>. Directories are walked here, on the machine that can see
/// them; entry names are relative to the drop, so each item lands under its own name.
/// </summary>
public static class TarTreeStreamer
{
    /// <param name="onBytesWritten">
    /// Called after EVERY write the destination accepts (progress is reported only per 256 KB) —
    /// the activity signal for a <see cref="SilenceDeadline"/> on the channel behind it.
    /// </param>
    public static async Task<TreeUploadResult> WriteAsync(
        IReadOnlyList<string> localPaths, Stream destination,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct,
        Action? onBytesWritten = null)
    {
        var (_, total, _) = LocalTreeInventory.Measure(localPaths, ct);
        var counting = new CountingStream(destination, total, progress, onBytesWritten);
        var files = 0;
        var skippedLinks = new List<string>();

        await using (var gzip = new GZipStream(counting, CompressionLevel.Fastest, leaveOpen: true))
        await using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            try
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
            catch
            {
                // A failure mid-tree must not reach the host as a valid archive: disposing the
                // tar and gzip writers below would append the end-of-archive blocks and the gzip
                // trailer, the host's tar would exit 0 on the PARTIAL tree, and the placement
                // would commit it. Cut the stream instead, so the host sees a truncated archive.
                counting.Abort();
                throw;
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
        private readonly Action? _onBytesWritten;
        private long _written;
        private long _lastReported;
        public string? CurrentItem { get; set; }

        public CountingStream(Stream inner, long total, IProgress<TreeUploadProgress>? progress,
            Action? onBytesWritten)
        {
            _inner = inner; _total = total; _progress = progress; _onBytesWritten = onBytesWritten;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() { if (!_aborted) _inner.Flush(); }
        public override Task FlushAsync(CancellationToken ct) => _aborted ? Task.CompletedTask : _inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private bool _aborted;

        /// <summary>Drops every later write and flush: what the writers emit while unwinding never reaches the host.</summary>
        public void Abort() => _aborted = true;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_aborted) return;
            _inner.Write(buffer, offset, count);
            Count(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (_aborted) return;
            await _inner.WriteAsync(buffer, ct);
            Count(buffer.Length);
        }

        private void Count(int n)
        {
            _written += n;
            _onBytesWritten?.Invoke();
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
/// Staged placement on a POSIX host — the remote counterpart of <see cref="LocalTreeCopy.CopyFileAsync"/>.
/// Incoming files land in a staging directory INSIDE the destination (so the same filesystem),
/// and only once every byte has arrived is each one renamed over its target. <c>tar xzf -</c> and
/// <c>cp -a</c> write their targets in place: a cancelled upload or a dropped connection left an
/// existing file truncated to however much had arrived. Staged, an interruption costs the staging
/// directory and nothing else, and a rename is the only moment a target changes.
/// </summary>
public static class StagedPlacementScript
{
    /// <summary>
    /// Makes <c>$DST</c> absolute and creates <c>$STG</c> under it, removed however the script
    /// ends. A signal is turned into an exit so the EXIT trap runs for it too (dash does not run
    /// one on an untrapped signal), which is what a dropped SSH channel delivers.
    /// </summary>
    public const string Begin =
        "DST=$(cd \"$DST\" && pwd); STG=$(mktemp -d \"$DST/.beagle-upload.XXXXXX\"); " +
        "trap 'rm -rf \"$STG\"' EXIT; trap 'exit 1' HUP INT TERM; ";

    /// <summary>
    /// Moves the staged tree into <c>$DST</c>: directories are created (merging into ones already
    /// there), then every other entry is renamed into place. A file is never moved INTO an
    /// existing directory of its own name — plain <c>mv</c> would nest it there silently.
    /// <para>
    /// Nor into a directory a SYMLINK of its own name points at: the directory check exempts a
    /// link, and <c>mv -f file link-to-dir</c> follows the link and drops the file inside its
    /// target — outside the destination, under the wrong name, with the link left as it was. The
    /// link itself is replaced instead, which is what GNU <c>mv -T</c> does; it is removed first
    /// rather than passing <c>-T</c>, which BSD <c>mv</c> (macOS hosts) does not have.
    /// </para>
    /// <para>
    /// Nor THROUGH a symlink at any level below <c>$DST</c>. <c>mkdir -p "$DST/cfg/x"</c> and
    /// <c>mv -f f "$DST/cfg/authorized_keys"</c> both follow a <c>cfg -&gt; ~/.ssh</c> already on
    /// the host, so a drop of <c>cfg/authorized_keys</c> overwrote the real one. Every existing
    /// component under <c>$DST</c> is checked with <c>[ -L ]</c> before anything is created or
    /// moved — a directory's own name included, since its contents would land behind it — and a
    /// link refuses the commit, as <see cref="LocalTreeCopy"/> refuses one locally.
    /// <c>$DST</c> itself is the user's choice and may be (or sit behind) a link.
    /// POSIX parameter expansion only, so dash and BSD <c>sh</c> run it unchanged.
    /// </para>
    /// </summary>
    public const string Commit =
        "(cd \"$STG\" && " +
        "find . -type d -exec sh -c 'for d; do p=$d; " + RefuseLinkedComponents +
        "mkdir -p \"$0/$d\" || exit 1; done' \"$DST\" {} + && " +
        "find . ! -type d -exec sh -c 'for f; do p=${f%/*}; " + RefuseLinkedComponents +
        "if [ -d \"$0/$f\" ] && [ ! -L \"$0/$f\" ]; then echo \"$f: a directory is in the way\" >&2; exit 1; fi; " +
        "if [ -L \"$0/$f\" ]; then rm -f \"$0/$f\" || exit 1; fi; " +
        "mv -f \"$f\" \"$0/$f\" || exit 1; done' \"$DST\" {} +)";

    /// <summary>
    /// Inside <see cref="Commit"/>'s per-entry shell (<c>$0</c> = <c>$DST</c>): walks every
    /// component of the relative path <c>$p</c> (a <c>find</c> path, <c>./a/b</c>) under <c>$0</c>
    /// and exits non-zero at the first one that is a symlink. Runs inside single quotes, so it
    /// carries none.
    /// </summary>
    internal const string RefuseLinkedComponents =
        "r=$0; rest=${p#./}; " +
        "while [ -n \"$rest\" ] && [ \"$rest\" != . ]; do " +
        "c=${rest%%/*}; r=$r/$c; " +
        "if [ -L \"$r\" ]; then echo \"$p: a symbolic link is in the way\" >&2; exit 1; fi; " +
        "case $rest in */*) rest=${rest#*/};; *) rest=;; esac; " +
        "done; ";
}

/// <summary>
/// The script a WSL distro runs to place dropped items: the Windows path is translated by the
/// distro's own <c>wslpath</c> (never a hand-rolled <c>/mnt/c</c> rewrite), then <c>rsync -a</c>
/// when the distro has it — rsync writes each file beside its target and renames it, so it is
/// already staged — and otherwise <c>cp -a</c> into a staging directory that is committed at the
/// end (<see cref="StagedPlacementScript"/>). Pure, so it is unit-testable without WSL.
/// </summary>
public static class WslTreeUploadScript
{
    public static string Build(IReadOnlyList<string> windowsPaths, string remoteDir)
    {
        var sb = new StringBuilder();
        sb.Append("set -e; DST=").Append(PosixShell.DirectoryExpression(remoteDir)).Append("; mkdir -p \"$DST\"; ");
        sb.Append("if command -v rsync >/dev/null 2>&1; then M=rsync; else M=cp; ")
            .Append(StagedPlacementScript.Begin).Append("fi; ");
        foreach (var path in windowsPaths)
        {
            sb.Append("SRC=$(wslpath -u ").Append(PosixShell.Quote(path)).Append("); ");
            // rsync reads a trailing slash as "the directory's CONTENTS": a folder dropped as
            // `C:\proj\` scattered its files into the destination instead of landing as proj/.
            // cp -a means the directory either way, so only the rsync arm ever differed.
            sb.Append("while [ \"${SRC%/}\" != \"$SRC\" ] && [ -n \"${SRC%/}\" ]; do SRC=${SRC%/}; done; ");
            sb.Append("if [ \"$M\" = rsync ]; then rsync -a \"$SRC\" \"$DST/\"; else cp -a \"$SRC\" \"$STG/\"; fi; ");
        }
        sb.Append("if [ \"$M\" = cp ]; then ").Append(StagedPlacementScript.Commit).Append("; fi; ");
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

/// <summary>
/// The command an SSH host runs to receive a streamed tree: unpack into a staging directory, and
/// place it only when the whole archive arrived (<see cref="StagedPlacementScript"/>). A stream cut
/// short ends <c>tar</c> with an error, the script stops there, and the destination is untouched.
/// </summary>
public static class SshTreeUploadCommand
{
    /// <summary>The script itself, as <c>sh</c> reads it.</summary>
    public static string BuildScript(string remoteDir)
        => "set -e; DST=" + PosixShell.DirectoryExpression(remoteDir) + "; mkdir -p \"$DST\"; " +
           StagedPlacementScript.Begin + "tar xzf - -C \"$STG\"; " + StagedPlacementScript.Commit;

    /// <summary>
    /// Wrapped in <c>sh -c</c>: an exec request is run by the account's login shell, which need
    /// not be a POSIX one.
    /// </summary>
    public static string Build(string remoteDir) => "sh -c " + PosixShell.Quote(BuildScript(remoteDir));
}
