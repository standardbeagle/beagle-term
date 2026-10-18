namespace BeagleTerm.PowerShell;

/// <summary>
/// A file read for editing (<c>file.read</c> with no ceiling). Beyond the text it carries what the
/// editor needs to save it back SAFELY:
/// <list type="bullet">
/// <item><see cref="ResolvedPath"/> — the absolute path on the session's host. The editor pins it
/// on open and saves only to it, so a later <c>cd</c> cannot retarget a relative path (B03).</item>
/// <item><see cref="Version"/> — the baseline the buffer is based on; a save passes it back and is
/// refused if the file has changed since (B04).</item>
/// <item><see cref="TextEncoding"/> / <see cref="Newline"/> — the representation to reproduce on
/// save, and <see cref="Editable"/> false (with <see cref="UnsupportedReason"/>) for content that
/// cannot be represented as editable text at all (B09).</item>
/// </list>
/// </summary>
public sealed record FileEditRead(string? Content, bool IsNew, string? Error)
{
    public string? ResolvedPath { get; init; }
    public string? Version { get; init; }
    public string? TextEncoding { get; init; }
    public string? Newline { get; init; }
    public bool MixedNewlines { get; init; }
    public bool Editable { get; init; } = true;
    public string? UnsupportedReason { get; init; }

    public static FileEditRead Failed(string error) => new(null, false, error);
}

/// <summary>
/// A save from the editor. <see cref="ExpectedVersion"/> null is an unconditional write (an
/// explicit "overwrite"); otherwise the host replaces the file only if it is still that version.
/// </summary>
public sealed record FileEditWriteRequest(string Content)
{
    public string? ExpectedVersion { get; init; }
    public string? TextEncoding { get; init; }
    public string? Newline { get; init; }
}

/// <summary>Why a conditional save did not replace the file; see <c>FileConflictReasons</c>.</summary>
public sealed record FileWriteConflict(string Reason, string? CurrentVersion);

/// <summary>
/// The outcome of a save. Exactly one of: <see cref="Success"/> (with the new <see cref="Version"/>),
/// a <see cref="Conflict"/> (nothing written, the draft is intact), or an <see cref="Error"/>.
/// </summary>
public sealed record FileEditWrite(bool Success, string? Path, string? Error)
{
    public string? Version { get; init; }
    public FileWriteConflict? Conflict { get; init; }

    public static FileEditWrite Failed(string error) => new(false, null, error);
}
