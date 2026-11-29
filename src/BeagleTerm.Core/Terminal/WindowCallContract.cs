namespace BeagleTerm.Terminal;

/// <summary>
/// The fixed vocabulary of <c>window.call</c> — the request any host's terminal makes of the
/// BeagleTerm window's overlays and panels (editors, viewers, widget panels, agent chats, the dock,
/// browser panels). One copy, read by both ends: the daemon's <c>window.call</c> handler and the GUI's
/// window hub (which also serves the control socket's <c>window</c> method).
///
/// <para>
/// A failure is a reason from <see cref="Reasons"/> and that reason's fixed text. Free text from the
/// window never crosses as a message: only a reason from the set (anything else is <c>failed</c>) and,
/// for <c>invalid</c> / <c>failed</c>, a <c>detail</c> scrubbed by <see cref="ScrubDetail"/>.
/// </para>
/// </summary>
public static class WindowCallContract
{
    public const int MaxCmdChars = 64;
    public const int MaxDetailChars = 200;

    /// <summary>
    /// The window's surfaces a caller may address. <c>window</c> is the window itself
    /// (<c>screenshot</c>), answered by the GUI backend rather than the page.
    /// </summary>
    public static readonly IReadOnlySet<string> Domains = new HashSet<string>(StringComparer.Ordinal)
    {
        "editor", "viewer", "panel", "overlay", "chat", "dock", "browser", "window",
    };

    /// <summary>Every reason a window call can fail with, and the fixed text it is reported with.</summary>
    public static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["no-window"] = "No BeagleTerm window is attached to this host",
        ["timeout"] = "The BeagleTerm window did not answer in time",
        ["window-gone"] = "The BeagleTerm window closed before answering",
        ["busy"] = "Too many window requests are waiting",
        ["not-found"] = "The window has nothing that matches",
        ["ambiguous"] = "More than one thing matches; use its id",
        ["refused"] = "The window refused the request",
        ["unsupported"] = "The window does not support that request",
        ["invalid"] = "The request is not valid",
        ["dirty"] = "It has unsaved changes",
        ["failed"] = "The window could not do it",
    };

    /// <summary><paramref name="reason"/> when it is one of <see cref="Reasons"/>, else <c>failed</c>.</summary>
    public static string ReasonOrFailed(string? reason) =>
        reason is not null && Reasons.ContainsKey(reason) ? reason : "failed";

    /// <summary>A command word: 1–<see cref="MaxCmdChars"/> letters, digits, '-', '_', '.'.</summary>
    public static bool IsCommandWord(string? cmd) =>
        cmd is { Length: > 0 and <= MaxCmdChars } && cmd.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>
    /// A window's detail as it may cross: only for <c>invalid</c> / <c>failed</c>, control characters
    /// dropped, at most <see cref="MaxDetailChars"/>. Null when nothing is left.
    /// </summary>
    public static string? ScrubDetail(string? reason, string? detail)
    {
        if (reason is not ("invalid" or "failed") || string.IsNullOrWhiteSpace(detail)) return null;
        var clean = new string(detail.Where(c => !char.IsControl(c)).Take(MaxDetailChars).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }
}
