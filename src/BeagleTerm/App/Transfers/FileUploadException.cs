namespace BeagleTerm.App.Transfers;

/// <summary>Why a file upload stopped. Size is never one of them.</summary>
public enum FileUploadFailure
{
    /// <summary>The host answered no, in its own allowlisted words.</summary>
    Refused,
    /// <summary>The file changed or became unreadable while it was sent.</summary>
    Changed,
    /// <summary>The host's BeagleTerm does not know how to take a file this way.</summary>
    HostTooOld,
    /// <summary>The host stayed out of reach.</summary>
    ConnectionLost,
    /// <summary>The host was asked to put the file in its place, and whether it did can't be found out.</summary>
    Unknown,
}

/// <summary>
/// A file upload that stopped for a reason the user can act on. The message is one of the sentences here, or the daemon's own
/// allowlisted refusal; never an exception's text. So <c>ErrorSanitizer</c> forwards it verbatim (AGENTS.md security requirement 3).
/// </summary>
public sealed class FileUploadException : IOException
{
    public FileUploadFailure Reason { get; }

    private FileUploadException(FileUploadFailure reason, string message, Exception? inner = null) : base(message, inner) => Reason = reason;

    public static FileUploadException Refused(string daemonMessage) => new(FileUploadFailure.Refused, daemonMessage);

    public static FileUploadException Changed(Exception? inner = null) => new(FileUploadFailure.Changed,
        "The file changed while it was being sent, so nothing was put on the host. Try again when nothing is writing to it.", inner);

    public static FileUploadException HostTooOld() => new(FileUploadFailure.HostTooOld,
        "BeagleTerm on that host is too old to transfer files. Update it, then try again.");

    public static FileUploadException ConnectionLost(Exception? inner) => new(FileUploadFailure.ConnectionLost,
        "The connection to the host was lost, so the upload did not finish. Try again when the host is connected.", inner);

    public static FileUploadException Unknown(Exception? inner = null) => new(FileUploadFailure.Unknown,
        "The connection was lost while the host put the file in its place, so it may or may not be there. Look at it on the host before you send it again.", inner);
}
