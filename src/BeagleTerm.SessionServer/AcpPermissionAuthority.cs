using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's one answer to "what permission level does this <c>/acp</c> chat run at, and who may change it"
/// (<see cref="AcpPermissionLevel"/>). Pure: <see cref="AcpRpcHandler"/> gathers the facts and asks here.
///
/// <para>
/// <b>Allow all is the user's to set, and only the user's.</b> A window (the desktop window, or the web host relaying a
/// paired phone, whose device scopes it has already checked) is the user. Any other client — <c>beaglectl</c>, an MCP
/// server, an agent — is refused Allow all here, whatever it names: the one road for a non-window caller is
/// <c>chat open --permission allow-all</c>, where the daemon puts the question to the user in the window
/// (<see cref="WindowCallRpcHandler"/>, <see cref="UserConsent"/>) before the window opens the chat at that level.
/// Lowering a level is always allowed to whoever may change the chat at all: asking more often is never the unsafe side.
/// </para>
/// <para>
/// At create the level comes from, in order: an allow-all flag the user typed (<c>/acp agy
/// --dangerously-skip-permissions</c>, for that chat only); a level the caller asked for (<c>chat open --permission</c>);
/// the level the user last chose for this agent in this project on this host (<see cref="AcpPermissionMemory"/>); the
/// user's default from Settings; else Ask.
/// </para>
/// </summary>
internal static class AcpPermissionAuthority
{
    /// <summary>Fixed public text for a non-window caller asking for Allow all.</summary>
    public const string UserOnlyMessage =
        "Allow all is set only by the user, in the BeagleTerm window or on a paired phone";

    /// <summary>Where a create's level came from, as <c>acp.created</c> reports it.</summary>
    public static class Sources
    {
        public const string Typed = "typed";
        public const string Requested = "requested";
        public const string Remembered = "remembered";
        public const string Default = "default";
        public const string None = "none";
    }

    internal sealed record Decision(AcpPermissionLevel Level, string Source, string? Refusal);

    public static Decision ForCreate(bool callerIsWindow, bool typedAllowAll, AcpPermissionLevel? requested,
        AcpPermissionLevel? remembered, AcpPermissionLevel? userDefault)
    {
        var (level, source) = typedAllowAll ? (AcpPermissionLevel.AllowAll, Sources.Typed)
            : requested is { } r ? (r, Sources.Requested)
            : remembered is { } m ? (m, Sources.Remembered)
            : userDefault is { } d ? (d, Sources.Default)
            : (AcpPermissionLevel.Ask, Sources.None);
        return level == AcpPermissionLevel.AllowAll && !callerIsWindow
            ? new Decision(AcpPermissionLevel.Ask, source, UserOnlyMessage)
            : new Decision(level, source, null);
    }

    /// <summary>Why <paramref name="level"/> may not be set by this caller, or null when it may.</summary>
    public static string? RefuseSet(bool callerIsWindow, AcpPermissionLevel level) =>
        level == AcpPermissionLevel.AllowAll && !callerIsWindow ? UserOnlyMessage : null;

    /// <summary>Whether a change by this caller is remembered for the next chat: the user's own choice only.</summary>
    public static bool Remembers(bool callerIsWindow) => callerIsWindow;
}
