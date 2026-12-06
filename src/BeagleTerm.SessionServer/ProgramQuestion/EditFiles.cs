using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.SessionServer.ProgramQuestion;

/// <summary>
/// The checked open behind <c>edit.open</c> / <c>edit.request</c> (docs/protocols/program-edit.md, Paths): an absolute
/// path, symlinks resolved, the FINAL target opened without blocking (<see cref="RegularFileOpen"/>), and the opened
/// HANDLE checked — it is the file the resolved path names, a regular file, owned by the daemon's user — so a link
/// swapped between check and open cannot redirect it. The shape of <c>GitRpcHandler.ResolveContainedChild</c> +
/// <c>EnsureHandleRemainsContained</c>, without a root: a program with the token already runs as this user, so the
/// bound is "what the user may touch, as the user", never the daemon's (it never runs elevated).
///
/// <para>Errors never carry content, and say nothing about a file the user cannot reach beyond <c>not-permitted</c> —
/// not even whether it exists.</para>
/// </summary>
internal static class EditFiles
{
    /// <summary>The largest file an edit round edits (the spec's <c>editBytes</c>; at least 1 MiB).</summary>
    internal const int MaxEditBytes = 1024 * 1024;

    /// <summary>The largest saved text an <c>inline</c> outcome carries (<c>limits.inlineBytes</c>).</summary>
    internal const int MaxInlineBytes = 256 * 1024;

    internal sealed record Opened(string ResolvedPath, byte[]? Bytes, string? Hash);

    internal static string HashOf(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>
    /// Opens <paramref name="path"/> checked. With <paramref name="read"/>, reads it (refusing binary or oversized
    /// text) and hashes it; without, only proves it exists and is permitted (an offer reads nothing until the user acts).
    /// </summary>
    internal static Opened? Open(string path, bool read, out PqError? error)
    {
        error = null;
        if (!Path.IsPathFullyQualified(path) || path.Contains('\0'))
        {
            error = PqError.Bad("path must be an absolute path on this host");
            return null;
        }
        string resolved;
        try
        {
            var full = Path.GetFullPath(path);
            // The final target of every link along the way: what the handle must turn out to be.
            var info = new FileInfo(full);
            // A missing path has no link to resolve (ResolveLinkTarget throws on one): it is checked below.
            resolved = info.Exists || info.LinkTarget is not null
                ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full
                : full;
        }
        catch (Exception)
        {
            error = NotPermitted();
            return null;
        }
        if (!File.Exists(resolved))
        {
            // Absent and unreachable answer alike unless the directory is the user's to list.
            error = Directory.Exists(Path.GetDirectoryName(resolved)) && !Directory.Exists(resolved)
                ? new PqError(PqError.NotFound, "No such file")
                : NotPermitted();
            return null;
        }
        SafeFileHandle handle;
        try { handle = RegularFileOpen.Open(resolved, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None); }
        catch (Exception)
        {
            error = NotPermitted();
            return null;
        }
        using (handle)
        {
            // What was OPENED, not what was checked: a link swapped in between is caught here.
            if (ActualPath(handle, resolved) is not { } actual || !OwnedByUs(handle))
            {
                error = NotPermitted();
                return null;
            }
            resolved = actual;
            long length;
            try { length = RandomAccess.GetLength(handle); }
            catch (Exception) { error = NotPermitted(); return null; }
            if (!read) return new Opened(resolved, null, null);
            if (length > MaxEditBytes)
            {
                error = PqError.Large($"The file is larger than {MaxEditBytes} bytes");
                return null;
            }
            var bytes = new byte[length];
            try
            {
                var got = 0;
                while (got < bytes.Length)
                {
                    var n = RandomAccess.Read(handle, bytes.AsSpan(got), got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got != bytes.Length) Array.Resize(ref bytes, got);
            }
            catch (Exception) { error = NotPermitted(); return null; }
            if (!IsText(bytes))
            {
                error = new PqError(PqError.Binary, "The file is not UTF-8 text");
                return null;
            }
            return new Opened(resolved, bytes, HashOf(bytes));
        }
    }

    /// <summary>Text: valid UTF-8 (a byte-order mark allowed) with no NUL byte.</summary>
    internal static bool IsText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOf((byte)0) >= 0) return false;
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException) { return false; }
    }

    private static PqError NotPermitted() => new(PqError.NotPermitted, "That file cannot be edited from here");

    /// <summary>
    /// The real path of the opened handle (Linux: <c>/proc/self/fd</c>); null when it is not a plain file path. Where
    /// the host cannot say (Windows opened the final path itself; macOS <c>/dev/fd</c> is not a link) the resolved path.
    /// </summary>
    private static string? ActualPath(SafeFileHandle handle, string resolved)
    {
        if (!OperatingSystem.IsLinux()) return resolved;
        try
        {
            var actual = new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle().ToInt32()}").LinkTarget;
            return actual is { Length: > 0 } && actual.StartsWith('/') && !actual.EndsWith(" (deleted)", StringComparison.Ordinal) ? actual : null;
        }
        catch (Exception) { return null; }
    }

    // ---- the owner check: fstat's st_uid against geteuid ------------------------------------------------

    /// <summary>
    /// Whether the open file belongs to the daemon's own user. Windows: the user's own rights opened it, which is the
    /// bound there (no uid). A platform whose <c>struct stat</c> layout is not known here refuses.
    /// </summary>
    internal static bool OwnedByUs(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows()) return true;
        var offset = UidOffset();
        if (offset < 0) return false;
        var buf = new byte[256];
        var fd = handle.DangerousGetHandle().ToInt32();
        int rc;
        try { rc = fstat(fd, buf); }
        catch (EntryPointNotFoundException) { rc = __fxstat(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0 : 1, fd, buf); }
        if (rc != 0) return false;
        return BitConverter.ToUInt32(buf, offset) == geteuid();
    }

    private static int UidOffset()
    {
        if (OperatingSystem.IsLinux())
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => 28,   // dev, ino, nlink (8 each), mode (4), uid
                Architecture.Arm64 => 24, // dev, ino (8 each), mode, nlink (4 each), uid
                _ => -1,
            };
        if (OperatingSystem.IsMacOS()) return 16; // dev (4), mode, nlink (2 each), ino (8), uid
        return -1;
    }

    [DllImport("libc", SetLastError = true)] private static extern int fstat(int fd, byte[] buf);
    [DllImport("libc", SetLastError = true)] private static extern int __fxstat(int ver, int fd, byte[] buf);
    [DllImport("libc")] private static extern uint geteuid();
}
