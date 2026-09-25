using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer.Capabilities;

internal enum DbFileKind
{
    /// <summary>Nothing at the path, or it could not be examined.</summary>
    Missing,
    /// <summary>An ordinary file: the only kind db.connect will open.</summary>
    Regular,
    /// <summary>A directory, FIFO, socket, character or block device, or a Windows device path.</summary>
    Other
}

/// <summary>
/// Says what a path names WITHOUT opening it, so db.connect can refuse anything that is not a
/// regular file before the header sniff or SQLite touches it.
///
/// <para>
/// The case that matters is a FIFO: open(2) with O_RDONLY blocks until a writer appears, and
/// both <c>FileStream</c> (the header sniff) and SQLite open that way, so one <c>mkfifo</c>'d path
/// parked a db.* chain forever. A character device (<c>/dev/null</c>, <c>/dev/zero</c>) reports a
/// zero length, which the sniff accepts as an empty database, and some devices block on open too.
/// </para>
///
/// <para>
/// Managed .NET cannot see a FIFO on Unix. <c>FileSystemInfo.Attributes</c> sets only
/// Directory / ReadOnly / Hidden / ReparsePoint there and answers <c>Normal</c> for a FIFO, socket
/// or device; <c>File.GetUnixFileMode</c> masks the type bits off <c>st_mode</c>; and
/// <c>FileInfo.Length</c> is 0 for all of them, which is also a legitimate empty database. So
/// on Unix this calls <c>stat(2)</c> through the runtime's own PAL shim,
/// <c>SystemNative_Stat</c> in <c>libSystem.Native</c> — present beside every .NET runtime,
/// framework-dependent or self-contained, and the export the BCL itself uses for
/// <c>File.Exists</c>. Its <c>FileStatus</c> struct has a fixed, platform-independent layout whose
/// first two fields (<c>int Flags; int Mode;</c>) have not moved since .NET Core 1.0, and it copies
/// <c>st_mode</c> verbatim — unlike libc's <c>struct stat</c>, whose layout differs per
/// architecture and whose <c>stat</c> symbol older glibc does not even export.
/// </para>
///
/// <para>
/// This is a hang guard, not a security boundary: a path swapped between this stat and the
/// open can still reach SQLite, and the caller is an authenticated client running as the
/// daemon's uid. It stops the honest mistake — pointing the browser at a pipe or a device —
/// from wedging the connection chain. Tested on the Linux tier by
/// <c>DbRpcHandlerHardeningTests.Connect_RejectsAFifoWithoutBlocking</c>.
/// </para>
/// </summary>
internal static class DbFileClassifier
{
    private const int StatusBufferBytes = 512;   // FileStatus is ~130 bytes; room to grow.
    private const int ModeOffset = 4;            // int32 Flags; int32 Mode; ...
    private const int TypeMask = 0xF000;         // S_IFMT
    private const int RegularType = 0x8000;      // S_IFREG

    public static DbFileKind Classify(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return DbFileKind.Missing;
        return OperatingSystem.IsWindows() ? ClassifyWindows(path) : ClassifyUnix(path);
    }

    private static DbFileKind ClassifyWindows(string path)
    {
        // \\.\ is the device namespace (NUL, COM1, pipes, physical drives); \\?\ can reach it
        // too (\\?\GLOBALROOT\Device\...). Nothing the browser offers produces either prefix.
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith("//./", StringComparison.Ordinal) || path.StartsWith("//?/", StringComparison.Ordinal))
            return DbFileKind.Other;
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0
                ? DbFileKind.Other
                : DbFileKind.Regular;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            return DbFileKind.Missing;
        }
    }

    private static DbFileKind ClassifyUnix(string path)
    {
        var status = new byte[StatusBufferBytes];
        int result;
        try
        {
            // stat, not lstat: SQLite follows a symlink, so the TARGET is what must be regular.
            result = SystemNativeStat(path, status);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Fail closed: without a type check a FIFO can hang the chain.
            return DbFileKind.Other;
        }
        if (result != 0) return DbFileKind.Missing;
        var mode = BitConverter.ToInt32(status, ModeOffset);
        return (mode & TypeMask) == RegularType ? DbFileKind.Regular : DbFileKind.Other;
    }

    // A pinned blittable byte[] is written through in place; UTF-8 is what the PAL expects.
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Stat")]
    private static extern int SystemNativeStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] status);
}
