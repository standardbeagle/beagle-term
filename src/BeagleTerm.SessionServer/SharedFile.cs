using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.SessionServer;

/// <summary>
/// File opens and renames for the daemon's record files (transcripts, the check record) that survive
/// another handle on the same file — the Windows half of "a reader must never cost the writer a line".
///
/// <para>
/// On Windows an open is refused when an existing handle's share mode does not admit it, and a rename
/// over a file is refused unless every handle on it was opened with <see cref="FileShare.Delete"/>.
/// <c>File.OpenRead</c> shares <see cref="FileShare.Read"/> only, so a reader holding a transcript
/// open refused the writer's append (the line was logged and dropped) and its rotate (temp + rename);
/// <c>File.ReadAllText</c> did the same to the check record's rename. On Unix none of this exists,
/// which is why it only ever failed on Windows: <c>IOException: The process cannot access the file
/// '…jsonl' because it is being used by another process</c>.
/// </para>
///
/// <para>
/// Two halves. Every read here opens with <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>,
/// so OUR readers never block a writer; it reads the file as it was when it opened (a rename replaces
/// the name, not the open handle's contents). And handles we do not own — a scanner or indexer opening a
/// just-closed file for a moment, another tool reading with the default share — are outlasted by a
/// short, bounded retry on the sharing/lock violation, never waited on without limit.
/// </para>
/// </summary>
internal static class SharedFile
{
    /// <summary>
    /// Waits between attempts: about a third of a second in all, then the failure stands. Kept short because callers hold
    /// a lock, a client's requests or the daemon's shutdown meanwhile, and the transcripts' one writer answers their readers
    /// too. A record that must reach the disk is written again later (<c>ChatQueueService.ArmSaveRetry</c>), not waited for here.
    /// </summary>
    private static readonly int[] RetryDelaysMs = [10, 25, 50, 100, 200];

    /// <summary>A read that admits a concurrent writer, appender, rename-over or delete.</summary>
    public static FileStream OpenRead(string path) =>
        Retry(() => new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan));

    /// <summary>The whole file as text, opened as <see cref="OpenRead"/> does.</summary>
    public static string ReadAllText(string path)
    {
        using var stream = OpenRead(path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>An append handle that lets readers in (and does not mind one already there).</summary>
    /// <remarks>Unbuffered: a buffer keeps what the disk refused, and <c>SetLength</c> writes it again before it cuts, so the refused part could not be taken back.</remarks>
    public static FileStream OpenAppend(string path) =>
        Retry(() => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 0));

    /// <summary>A handle to write at any place of a file that is there, with readers let in, also one already there.</summary>
    public static FileStream OpenWrite(string path) =>
        Retry(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete, 81920, useAsync: true));

    /// <summary><c>File.Move(source, dest, overwrite: true)</c>, outlasting a handle briefly open on either.</summary>
    /// <remarks>
    /// On Windows, <c>File.Move</c> (MoveFileEx) refuses to replace a target that any handle holds open,
    /// <see cref="FileShare.Delete"/> or not — measured: a reader opened by <see cref="OpenRead"/> failed every
    /// rotate. A POSIX-semantics rename (<c>FileRenameInfoEx</c>, Windows 10 1709+ on NTFS) replaces such a
    /// target: the open handle keeps the old file's contents, the name gets the new one. Where the volume
    /// does not support it, the plain move is used.
    /// </remarks>
    public static void Replace(string source, string dest) => Retry(() =>
    {
        if (!OperatingSystem.IsWindows() || !TryPosixRenameWindows(source, dest))
            File.Move(source, dest, overwrite: true);
        return true;
    }, renameOrDelete: true);

    private const uint DeleteAccess = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint FileRenameFlagReplaceIfExists = 0x1;
    private const uint FileRenameFlagPosixSemantics = 0x2;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidFunction = 1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, IntPtr info, uint size);

    /// <summary>
    /// The POSIX-semantics replace. True when it renamed; false when this volume or OS does not offer it
    /// (the caller falls back to <c>File.Move</c>). Any other failure throws as <c>File.Move</c> would,
    /// so <see cref="Retry{T}"/> sees the same sharing violation it knows how to outlast.
    /// </summary>
    private static bool TryPosixRenameWindows(string source, string dest)
    {
        var target = Path.GetFullPath(dest);
        using var handle = CreateFileW(Path.GetFullPath(source), DeleteAccess | Synchronize,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw ToException(Marshal.GetLastWin32Error(), source);

        // FILE_RENAME_INFO: { DWORD Flags; (pad) HANDLE RootDirectory; DWORD FileNameLength; WCHAR FileName[] }.
        var nameOffset = IntPtr.Size == 8 ? 20 : 12;
        var nameBytes = target.Length * 2;
        var size = nameOffset + nameBytes + 2;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, 0, unchecked((int)(FileRenameFlagReplaceIfExists | FileRenameFlagPosixSemantics)));
            Marshal.WriteIntPtr(buffer, IntPtr.Size == 8 ? 8 : 4, IntPtr.Zero);
            Marshal.WriteInt32(buffer, nameOffset - 4, nameBytes);
            Marshal.Copy(target.ToCharArray(), 0, buffer + nameOffset, target.Length);
            if (SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, (uint)size)) return true;
            var error = Marshal.GetLastWin32Error();
            if (error is ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidFunction) return false;
            throw ToException(error, dest);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>A Win32 error as the exception <c>File.Move</c> would raise for it (HResult carried for <see cref="IsTransientlyInUse"/>).</summary>
    private static Exception ToException(int error, string path)
    {
        var message = $"{new Win32Exception(error).Message} : '{Path.GetFileName(path)}'";
        return error switch
        {
            2 => new FileNotFoundException(message, path),
            3 => new DirectoryNotFoundException(message),
            5 => new UnauthorizedAccessException(message),
            _ => new IOException(message, unchecked((int)0x80070000) | error),
        };
    }

    /// <summary><c>File.Delete</c>, outlasting a handle briefly open on it.</summary>
    public static void Delete(string path) => Retry(() =>
    {
        File.Delete(path);
        return true;
    }, renameOrDelete: true);

    /// <summary>
    /// Runs <paramref name="action"/>, retrying a sharing or lock violation a bounded number of times.
    /// Anything else — and the last violation — is thrown to the caller, whose failure handling is unchanged.
    /// </summary>
    internal static T Retry<T>(Func<T> action, bool renameOrDelete = false, Action<int>? sleep = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < RetryDelaysMs.Length && IsTransientlyInUse(ex, renameOrDelete))
            {
                (sleep ?? Thread.Sleep)(RetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>Attempts <see cref="Retry{T}"/> makes before giving up. Test seam.</summary>
    internal static int MaxAttempts => RetryDelaysMs.Length + 1;

    /// <summary>
    /// ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33); and, for a rename or delete on
    /// Windows, ERROR_USER_MAPPED_FILE (1224: a scanner reads the file through a mapping) and the access
    /// denial it meets while the target is still open or pending delete. Opens do not retry a denial: a
    /// file that really is read-only would cost every append the whole wait.
    /// </summary>
    internal static bool IsTransientlyInUse(Exception ex, bool renameOrDelete = false) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException or PathTooLongException => false,
        // The full Windows HRESULTs: on Unix an IOException's HResult is a raw errno, and 32 there is EPIPE.
        IOException io => io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
            || (renameOrDelete && io.HResult == unchecked((int)0x800704C8)),
        UnauthorizedAccessException => renameOrDelete && OperatingSystem.IsWindows(),
        _ => false,
    };
}
