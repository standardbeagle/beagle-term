using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's one answer to "what permission level does this <c>/acp</c> chat run at, and who may change it"
/// (<see cref="AcpPermissionLevel"/>). Pure: <see cref="AcpRpcHandler"/> gathers the facts and asks here.
///
/// <para>
/// <b>Allow all and Review are the user's to set, and only the user's</b> (<see cref="AcpPermissionPolicy.UserOnly"/>): at either, commands run with nobody looking. A window (the desktop window, or the web host relaying a
/// paired phone, whose device scopes it has already checked) is the user. Any other client — <c>beaglectl</c>, an MCP
/// server, an agent — is refused Allow all here, whatever it names: the one road for a non-window caller is
/// <c>chat open --permission allow-all</c>, where the daemon puts the question to the user in the window
/// (<see cref="WindowCallRpcHandler"/>, <see cref="UserConsent"/>) before the window opens the chat at that level.
/// A phone chooses it with the chat's level and no other way: a chat it starts or resumes is created as a non-user
/// caller's is, since starting one needs no Full terminal scope and Allow all does.
/// Lowering a level is always allowed to whoever may change the chat at all: asking more often is never the unsafe side.
/// </para>
/// <para>
/// At create the level comes from, in order: a level the caller asked for (<c>chat open --permission</c>); an allow-all
/// flag typed on the command (<c>/acp agy --dangerously-skip-permissions</c>, for that chat only); the level the user last
/// chose for this agent in this project on this host (<see cref="AcpPermissionMemory"/>); the user's default from
/// Settings; else Ask. An Allow all that a non-user caller did not ask for (remembered, or the default) is simply not
/// given to it: its chat starts at Ask.
/// </para>
/// <para>
/// <b>A resume never raises the level.</b> It continues at the level the conversation itself last had, not the one its
/// command line was typed with: a chat opened with the flag and lowered to Ask stays at Ask across a daemon restart.
/// With no record of its level, Allow all is not assumed.
/// </para>
/// </summary>
internal static class AcpPermissionAuthority
{
    /// <summary>Fixed public text for a non-window caller asking for Allow all.</summary>
    public const string UserOnlyMessage =
        "Allow all and BeagleTerm reviews are set only by the user, in the BeagleTerm window or on a paired phone";

    /// <summary>Fixed public text for a phone choosing an agent's own mode that skips every question.</summary>
    public const string ModeFromAPhoneMessage =
        "That mode lets the agent act without asking and keeps no record. Choose Allow all under Permissions instead, or set the mode on your computer";

    /// <summary>Where a create's level came from, as <c>acp.created</c> reports it.</summary>
    public static class Sources
    {
        public const string Typed = "typed";
        public const string Requested = "requested";
        public const string Remembered = "remembered";
        public const string Default = "default";
        public const string None = "none";
        /// <summary>The level the resumed conversation last had.</summary>
        public const string Resumed = "resumed";
    }

    internal sealed record Decision(AcpPermissionLevel Level, string Source, string? Refusal);

    /// <summary><paramref name="callerIsUser"/>: the window at the computer, opening the chat for the user rather than for a caller of
    /// <c>chat open</c> the user was not asked about.</summary>
    public static Decision ForCreate(bool callerIsUser, bool typedAllowAll, AcpPermissionLevel? requested,
        AcpPermissionLevel? remembered, AcpPermissionLevel? userDefault, bool resuming = false, AcpPermissionLevel? resumed = null)
    {
        if (resuming && resumed is { } own)
            return new Decision(AcpPermissionPolicy.UserOnly(own) && !callerIsUser ? AcpPermissionLevel.Ask : own, Sources.Resumed, null);
        var (level, source) = requested is { } r ? (r, Sources.Requested)
            : typedAllowAll ? (AcpPermissionLevel.AllowAll, Sources.Typed)
            : remembered is { } m ? (m, Sources.Remembered)
            : userDefault is { } d ? (d, Sources.Default)
            : (AcpPermissionLevel.Ask, Sources.None);
        if (!AcpPermissionPolicy.UserOnly(level)) return new Decision(level, source, null);
        if (resuming) return new Decision(AcpPermissionLevel.Ask, Sources.None, null);
        if (callerIsUser) return new Decision(level, source, null);
        var asked = source is Sources.Requested or Sources.Typed;
        return new Decision(AcpPermissionLevel.Ask, source, asked ? UserOnlyMessage : null);
    }

    /// <summary>Why <paramref name="level"/> may not be set by this caller, or null when it may.</summary>
    public static string? RefuseSet(bool callerIsWindow, AcpPermissionLevel level) =>
        AcpPermissionPolicy.UserOnly(level) && !callerIsWindow ? UserOnlyMessage : null;

    /// <summary>Whether a change by this caller is remembered for the next chat: the user's own choice only.</summary>
    public static bool Remembers(bool callerIsWindow) => callerIsWindow;
}
