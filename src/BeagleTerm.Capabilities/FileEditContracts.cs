namespace BeagleTerm.Capabilities;

/// <summary>
/// The text representations <c>file.read</c> reports and <c>file.write</c> reproduces for the
/// editor. A file is edited as text only when it decodes cleanly as one of these; anything else
/// (binary, BOM-less UTF-16, UTF-32, invalid UTF-8) is refused as read-only rather than turned into
/// an editable buffer that a save would rewrite as something else.
/// </summary>
public static class FileTextEncodings
{
    public const string Utf8 = "utf-8";
    public const string Utf8Bom = "utf-8-bom";
    public const string Utf16Le = "utf-16le";
    public const string Utf16Be = "utf-16be";

    public static bool IsSupported(string? name)
        => name is Utf8 or Utf8Bom or Utf16Le or Utf16Be;
}

/// <summary>Line-ending conventions a text save can reproduce.</summary>
public static class FileNewlines
{
    public const string Lf = "lf";
    public const string Crlf = "crlf";

    public static bool IsSupported(string? name) => name is Lf or Crlf;
}

/// <summary>
/// The version token vocabulary of <c>file.read</c> / <c>file.write</c>. A version is an opaque
/// string to every caller; the daemon compares tokens for equality only.
/// </summary>
public static class FileVersions
{
    /// <summary>"No file at this path" — what a new file is read as, and what a create expects.</summary>
    public const string Absent = "absent";
}

/// <summary>Why a conditional <c>file.write</c> did not replace the file.</summary>
public static class FileConflictReasons
{
    /// <summary>The file exists but its content is no longer the version the buffer was based on.</summary>
    public const string Modified = "modified";

    /// <summary>The buffer was based on an existing file, and nothing is at the path now.</summary>
    public const string Deleted = "deleted";

    /// <summary>The buffer expected no file (a new file / save-as), and one is there now.</summary>
    public const string Exists = "exists";
}
