namespace BeagleTerm.SessionServer;

/// <summary>
/// Who holds a terminal, as one client is told it: <c>you</c>, <c>other</c> or <c>none</c>, and, for a
/// window only, the other holder's id (what a named takeover has to pass back).
///
/// <para>
/// The daemon is the one that knows: a window that was refused a terminal ("held in another window") used to
/// learn nothing more about it, so its card stood after the other window closed, released the terminal or the
/// terminal ended. Every window now hears the holder with the terminal's activity (<c>process.activity</c>,
/// <c>process.listActivity</c>) and derives the card from it. A non-window caller (a terminal's agent) is told
/// whether it holds the terminal, never who does: the window's own refusal is the place that names a holder.
/// </para>
/// </summary>
internal static class ProcessHolding
{
    public const string You = "you";
    public const string Other = "other";
    public const string None = "none";

    /// <summary><c>you</c>, <c>other</c> or <c>none</c>, from the live holder's id as <paramref name="viewer"/> sees it.</summary>
    public static string HeldFor(string? liveHolderId, ServerClient viewer) =>
        liveHolderId is null ? None : string.Equals(liveHolderId, viewer.Id, StringComparison.Ordinal) ? You : Other;

    /// <summary>The other holder's id, for a window only; null otherwise.</summary>
    public static string? HolderIdFor(string? liveHolderId, ServerClient viewer) =>
        viewer.IsWindow && HeldFor(liveHolderId, viewer) == Other ? liveHolderId : null;
}
