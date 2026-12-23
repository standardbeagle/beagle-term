using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Transfers;

/// <summary>Why a file download stopped. Size is never one of them.</summary>
public enum FileDownloadFailure
{
    /// <summary>The host answered no, in its own allowlisted words.</summary>
    Refused,
    /// <summary>The file changed, was replaced or got shorter between two slices.</summary>
    Changed,
    /// <summary>This computer's disk has no room for the rest of it.</summary>
    NoSpace,
    /// <summary>The host's BeagleTerm can only send a file whole, and this one is too large for that.</summary>
    HostTooOld,
    /// <summary>The host kept answering that it is busy.</summary>
    Busy,
    /// <summary>The connection to the host ended.</summary>
    ConnectionLost,
    /// <summary>The file could not be written here for another reason.</summary>
    WriteFailed,
    /// <summary>Every byte arrived, but it could not be given its name. It is still there: the message says where.</summary>
    Kept,
}

/// <summary>
/// A file download that stopped for a reason the user can act on. The message is composed here from the reason and byte
/// counts, or is the daemon's own allowlisted refusal; never an exception's text, and a local path only to say where a kept
/// download is (the path a finished one reports too), so
/// <c>ErrorSanitizer</c> forwards it verbatim (AGENTS.md security requirement 3).
/// </summary>
public sealed class FileDownloadException : IOException
{
    public FileDownloadFailure Reason { get; }

    private FileDownloadException(FileDownloadFailure reason, string message, Exception? inner = null) : base(message, inner)
        => Reason = reason;

    /// <summary>The reason as the frontend's stable word.</summary>
    public string Code => Reason switch
    {
        FileDownloadFailure.Changed => "changed",
        FileDownloadFailure.NoSpace => "no-space",
        FileDownloadFailure.HostTooOld => "too-old",
        FileDownloadFailure.Busy => "busy",
        FileDownloadFailure.ConnectionLost => "disconnected",
        FileDownloadFailure.WriteFailed => "write-failed",
        FileDownloadFailure.Kept => "kept",
        _ => "refused",
    };

    public static FileDownloadException Refused(string daemonMessage) => new(FileDownloadFailure.Refused, daemonMessage);

    public static FileDownloadException Changed() => new(FileDownloadFailure.Changed,
        "The file changed on the host while it was being downloaded, so nothing was kept. Try again when nothing is writing to it.");

    public static FileDownloadException NoSpace(long needed, long free, Exception? inner = null) => new(FileDownloadFailure.NoSpace,
        "Not enough free space on this computer: the file needs about " + DiskRoom.Describe(needed, free), inner);

    public static FileDownloadException HostTooOld() => new(FileDownloadFailure.HostTooOld,
        "BeagleTerm on that host is too old to send a file this large. Update BeagleTerm on that host, then try again.");

    public static FileDownloadException Busy() => new(FileDownloadFailure.Busy,
        "The host stayed too busy to send the file. Try again in a moment.");

    public static FileDownloadException ConnectionLost(Exception inner) => new(FileDownloadFailure.ConnectionLost,
        "The connection to the host was lost, so nothing was kept.", inner);

    public static FileDownloadException WriteFailed(Exception inner) => new(FileDownloadFailure.WriteFailed,
        "The file could not be saved to this computer.", inner);

    /// <param name="wanted">The name it should have had.</param>
    /// <param name="path">Where it is now.</param>
    public static FileDownloadException Kept(string wanted, string path, Exception inner) => new(FileDownloadFailure.Kept,
        $"The download is complete, but it could not be named \"{wanted}\": this computer kept refusing the rename. Another "
        + $"program, such as a virus scanner, may be using it. Nothing was lost. It is here: {path}", inner);
}
