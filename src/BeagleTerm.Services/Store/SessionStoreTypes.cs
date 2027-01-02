namespace BeagleTerm.Store;

/// <summary>
/// The persisted desktop layout as one read (<see cref="SessionStore.ReadLayoutRows"/>): each
/// desktop row with its layout blob, and its processes and attachments keyed by desktop id.
/// </summary>
public sealed record LayoutRows(
    IReadOnlyList<(Desktop Desktop, string? LayoutJson)> Desktops,
    ILookup<string, DesktopProcess> Processes,
    ILookup<string, DesktopAttachment> Attachments);

/// <summary>
/// A saved connection configuration (SSH, WSL, Docker, local).
/// </summary>
public sealed record ConnectionProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string TransportKind { get; init; }
    public string? Hostname { get; init; }
    public int Port { get; init; } = 22;
    public string? Username { get; init; }
    public string? Distro { get; init; }
    public string? Container { get; init; }
    public string? AuthMethod { get; init; }
    public string? IdentityFiles { get; init; }
    public string? SshConfigHost { get; init; }
    public string? Color { get; init; }
    public string? Icon { get; init; }
    public int SortOrder { get; init; }
    /// <summary>
    /// The host is always listed in the rail, in profile order, connected or not and whether or not
    /// a desktop is open on it. Connecting stays the user's act: a pinned host is never connected
    /// on its own.
    /// </summary>
    public bool AlwaysShow { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>
/// A persistent desktop layout (tab arrangement).
/// </summary>
public sealed record Desktop
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int SortOrder { get; init; }
    public bool IsActive { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    /// <summary>
    /// When this desktop stopped being a tab, or null while it is one.
    ///
    /// <para>
    /// Detached is not closed. Everything the desktop owns — processes, attachments, layout — is
    /// still here and still running in the daemon; it is simply not on screen, and can be brought
    /// back. Ending its work is <c>shutdown</c>, a separate and deliberate act.
    /// </para>
    /// <para>
    /// A timestamp rather than a bool because the reconnect list wants to say how long ago, and
    /// "detached" is exactly "has a detach time".
    /// </para>
    /// </summary>
    public DateTime? DetachedAt { get; init; }

    /// <summary>
    /// What was live and blocked in the desktop when it was closed, as the layout's JSON (see
    /// <c>BeagleTerm.Layout.DesktopCloseSummary</c>). Opaque here; null while it is a tab, and for
    /// a desktop detached before the summary existed.
    /// </summary>
    public string? CloseSummaryJson { get; init; }

    /// <summary>
    /// The desktop's home machine: the host of its first terminal, as that terminal's row named it
    /// (<c>local</c>, else its source URI — <see cref="BeagleTerm.Layout.DesktopHomeHost"/>). Fixed once
    /// set; only the user changes it. Null for a desktop that has never held a terminal.
    /// </summary>
    public string? HomeHostKey { get; init; }

    /// <summary>The layout file this desktop was opened from; null for one that was made any other way.</summary>
    public OpenedLayout? OpenedLayout { get; init; }
}

/// <summary>
/// Which layout file a desktop was opened from: the root of the working tree that holds it and the layout's name
/// (docs/features/desktop-layouts.md). Opening the same one again finds this desktop instead of starting its programs twice.
/// </summary>
public sealed record OpenedLayout(string Root, string Name);

/// <summary>
/// A process within a desktop.
/// </summary>
public sealed record DesktopProcess
{
    public required string Id { get; init; }
    public required string DesktopId { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? Command { get; init; }
    public string? ConnectionProfileId { get; init; }
    public string? SourceKind { get; init; }
    public string? SourceUri { get; init; }
    public string? Cwd { get; init; }
    public string State { get; init; } = "running";
    public int? Pid { get; init; }
    public bool IsForeground { get; init; }
    public int SortOrder { get; init; }
    public DateTime CreatedAt { get; init; }

    /// <summary>
    /// For a desktop-level PTY: the daemon's <c>process.*</c> id the terminal runs under (the
    /// session-manager process id-space, the same one an inline PTY attachment is keyed by). Null
    /// for PowerShell processes, and for PTY rows written before this was recorded — restore keeps
    /// those as inert tiles, because without it nothing can be asked whether the PTY still lives.
    /// </summary>
    public string? DaemonProcessId { get; init; }

    /// <summary>
    /// The tags (docs/features/events.md) of the daemon process this row was last bound to: the
    /// daemon mirrors them here so a restart keeps them, and gives them back to the next process
    /// bound to the row. Null = none recorded.
    /// </summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>
    /// The daemon instance that owned <see cref="DaemonProcessId"/> when it was recorded. Same
    /// meaning and same use as <see cref="DesktopAttachment.DaemonInstanceId"/>: a recorded PTY
    /// missing from the live list exited if the daemon is the same one, and is a restart casualty
    /// if it is not. Null means "cannot prove a restart".
    /// </summary>
    public string? DaemonInstanceId { get; init; }

    /// <summary>
    /// The session-manager key the PTY was spawned under — what a reconnect presents to get the
    /// same <c>SessionManagerInstance</c> (and so the same process list) back. The host is
    /// <see cref="SourceKind"/>/<see cref="SourceUri"/>, as for every other process. Null means
    /// the process id itself, which is what a desktop-level PTY keys its session on.
    /// </summary>
    public string? SessionKey { get; init; }

    /// <summary>
    /// For a desktop-level PTY: the arguments the command was started with, as the argv list it
    /// was spawned with. Kept apart from <see cref="Command"/> because a restart must relaunch the
    /// same argv, and re-splitting a joined string on whitespace is exactly what loses a quoted
    /// argument. Null means "no args recorded" (PowerShell processes, and rows written before this
    /// existed); restore then falls back to the command alone.
    /// </summary>
    public IReadOnlyList<string>? Args { get; init; }

    /// <summary>
    /// For a terminal a layout file named and nobody has started yet: the whole command it waits with, program first.
    /// Apart from <see cref="Args"/> on purpose: a row with <see cref="Args"/> and no daemon process is started by the
    /// next window that shows it, and a row with neither is started by nothing, also in a window that predates this field.
    /// Starting it moves the command to <see cref="Args"/> and clears this, for good.
    /// </summary>
    public IReadOnlyList<string>? Waiting { get; init; }

    /// <summary>
    /// Where the process is shown on its desktop — a pane, or the drawer (the dock) — and a pinned
    /// pane size. Null means "never set": a pane, which is what every process was before placement
    /// moved out of the GUI's <c>dock.docked</c> preference and into the desktop that owns it, so a
    /// CLI on any host can dock and undock.
    /// </summary>
    public ProcessPlacement? Placement { get; init; }

    /// <summary>
    /// Where <see cref="Name"/> came from: <see cref="ProcessNameSources.User"/> when someone chose it
    /// (Rename, a pane title set on purpose), <see cref="ProcessNameSources.Auto"/> when it is what the
    /// process was launched under (the command line typed at a prompt — `cdsp -c` for an alias of
    /// claude). Null for a row written before this was recorded; the GUI decides those by shape.
    /// Recorded, never inferred from comparing the name with <see cref="Command"/>: a row's command is
    /// what the program resolved to, which an alias or a wrapper makes differ from what was typed.
    /// </summary>
    public string? NameSource { get; init; }

    /// <summary>
    /// Where the process was last seen working (<see cref="ProcessPlaces"/>): its directory and the
    /// repository it is in, as the host's daemon last reported them, recorded by the window that saw
    /// it. Kept so a terminal whose host cannot be reached right now still says which project it is
    /// in — the Projects lens grouped every one of them under "Unknown repository" while the host
    /// was down, because the place was only ever read from the live session. Opaque JSON to the
    /// layout; null = never reported.
    /// </summary>
    public string? Place { get; init; }

    /// <summary>
    /// This row is its desktop's CLI: the one console that spawns everything else on the desktop
    /// (docs/features/cli.md). Assigned once per desktop by <c>LayoutService.Load</c>; at most one
    /// row per desktop keeps it.
    /// </summary>
    public bool IsCli { get; init; }

    /// <summary>
    /// For a machine shell: the CLI it belongs to. A machine shell is an ordinary shell row on another
    /// machine that the CLI runs commands in; it is never drawn as a tab. Null for every other row.
    /// </summary>
    public string? ConsoleOf { get; init; }

    /// <summary>The CLI's machines, target and shell. Null for a non-CLI row, or a CLI that has none yet.</summary>
    public ConsoleSettings? Console { get; init; }

    /// <summary>
    /// The next acceptance number (read-only here): written only by
    /// <see cref="SessionStore.AcceptConsoleCommand"/>, never by the row upsert, so a stale model
    /// cannot move it backwards.
    /// </summary>
    public long ConsoleNextSeq { get; init; } = 1;
}

/// <summary>
/// The bound on <see cref="DesktopProcess.Place"/>. The layout stores the place as the window
/// sent it and decides nothing about it, but it is the window's word, so it is held to a JSON
/// object of bounded size: anything else is not stored.
/// </summary>
public static class ProcessPlaces
{
    /// <summary>The longest place kept: a path, a remote URL and a branch fit with room to spare.</summary>
    public const int MaxChars = 4096;

    /// <summary>A JSON object within <see cref="MaxChars"/>, else null.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxChars) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(value);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object ? value : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>The values of <see cref="DesktopProcess.NameSource"/>.</summary>
public static class ProcessNameSources
{
    public const string User = "user";
    public const string Auto = "auto";

    /// <summary>A known value, else null (an unknown one is not stored).</summary>
    public static string? Normalize(string? value) => value switch
    {
        User => User,
        Auto => Auto,
        _ => null,
    };
}

/// <summary>
/// A process's place on its desktop. <see cref="Kind"/> is <c>pane</c> or <c>drawer</c>;
/// <see cref="Size"/> is a pinned pane size in percent (1-100) and only means something with
/// <see cref="Pinned"/>. <see cref="Column"/> is the dock column (<c>BeagleTerm.Layout.DockColumns</c>)
/// it sits in while it is in the drawer; null is the first column, which is where every process
/// docked before the dock had columns sits.
/// </summary>
public sealed record ProcessPlacement(string Kind, int? Size = null, bool Pinned = false, string? Column = null)
{
    public const string Pane = "pane";
    public const string Drawer = "drawer";
    public static bool IsKnownKind(string? kind) => kind is Pane or Drawer;
}

/// <summary>
/// Something a desktop displays that is not one of its <see cref="DesktopProcess"/>es, and that a
/// reload therefore has to be told about: an inline PTY, an agent chat, a widget panel.
///
/// <para>
/// A PTY started from the command line renders inline inside an execution block, an agent chat and
/// a widget panel render beside it. None is a desktop process, so without this link a reload had no
/// way to know which desktop owned them and dropped them.
/// </para>
///
/// <para>
/// One table for all of them because they need the same shared facts — which desktop, which owning
/// process, which host, when — and restore is the same walk over one desktop's attachments.
/// <see cref="Kind"/> is what keeps each from being restored down another's path, and
/// <see cref="PayloadJson"/> is where a kind puts what only it needs.
/// </para>
///
/// <para>
/// <b>Not every attachment is a session.</b> A widget panel has no session id, no command, and no
/// daemon that owns it — it is a binding (which repository, on which host) that restore
/// re-establishes rather than reattaches. That distinction is what forced this type to stop being
/// called <c>DesktopPtySession</c>; see <see cref="DesktopAttachmentKinds.IsSession"/>.
/// </para>
/// </summary>
public sealed record DesktopAttachment
{
    /// <summary>
    /// Identity of the attachment. For session kinds this IS the session id, so re-recording a
    /// session is idempotent. For kinds that are not sessions (<c>widget</c>) it is an id the
    /// frontend mints and keeps stable across a reload.
    /// </summary>
    public required string AttachmentId { get; init; }
    public required string DesktopId { get; init; }
    /// <summary>The desktop process this attachment belongs to, when known.</summary>
    public string? OwnerProcessId { get; init; }
    /// <summary>
    /// What the session was started as. Null for kinds that are not sessions — a widget panel was
    /// not started by a command, and inventing one for it would be a field that reads as data.
    /// </summary>
    public string? Command { get; init; }
    public string? SourceKind { get; init; }
    public string? SourceUri { get; init; }
    public DateTime CreatedAt { get; init; }

    /// <summary>
    /// Kind-specific state, as a JSON object. Everything a kind needs beyond the shared columns
    /// lives here rather than as a column that is null for every other kind — which is how this
    /// table accumulated <c>command</c> and <c>daemon_instance_id</c> in the first place.
    /// Null when the kind needs nothing extra.
    /// </summary>
    public string? PayloadJson { get; init; }

    /// <summary>
    /// What kind of thing this row names: <c>pty</c> (the original and the default, so every
    /// pre-existing row keeps its meaning), an agent surface — <c>acp</c>, <c>claude</c>, the legacy <c>copilot</c> — or
    /// <c>widget</c> for a panel binding. Restore dispatches on it; a row sent down the wrong
    /// path is looked up in an id-space that does not contain it, comes back "not found", and is
    /// silently forgotten.
    /// </summary>
    public string Kind { get; init; } = "pty";

    /// <summary>
    /// The daemon instance that owned this session when it was recorded, or null for rows written
    /// before daemons reported one.
    ///
    /// <para>
    /// This is what lets restore tell two very different situations apart. A recorded session that
    /// is not in the live list either exited on its own while the GUI was away — forget it, or
    /// dead tiles pile up forever — or is a casualty of the daemon restarting, which took every
    /// session with it. Same observation, opposite correct response. Without this the second case
    /// was treated as the first, so a restart silently DELETED every linkage row and the desktop's
    /// contents eroded to nothing across restarts.
    /// </para>
    /// <para>
    /// Meaningless for kinds that own no daemon resource (<c>widget</c>), which leave it null.
    /// </para>
    /// </summary>
    public string? DaemonInstanceId { get; init; }
}

/// <summary>Well-known <see cref="DesktopAttachment.Kind"/> values.</summary>
public static class DesktopAttachmentKinds
{
    /// <summary>An inline PTY, restored in the <c>process:*</c> id-space.</summary>
    public const string Pty = "pty";
    /// <summary>An ACP agent chat, restored through <c>acp:attach</c>.</summary>
    public const string Acp = "acp";
    /// <summary>
    /// A GitHub Copilot SDK chat — legacy. The SDK is gone (Copilot CLI is an ACP agent now); a recorded one restores
    /// read-only over its transcript (<c>copilot.transcript</c>) and has nothing running to stop.
    /// </summary>
    public const string Copilot = "copilot";
    /// <summary>
    /// A Claude chat. Unlike the other agent chats it has no journal of its own — it rides a
    /// pipes process in the <c>process:*</c> id-space, so restore verifies it against the
    /// session manager's process list and reattaches with <c>process.attach</c>, whose ring
    /// replay for a pipe IS the JSONL transcript.
    /// </summary>
    public const string Claude = "claude";
    /// <summary>A widget panel binding. Not a session: nothing to reattach, only to re-bind.</summary>
    public const string Widget = "widget";
    /// <summary>
    /// An open file-editor overlay. A binding like <see cref="Widget"/>: the payload carries the
    /// path and, while the buffer is dirty, the unsaved draft — so a reload reopens the editor
    /// with the user's edits instead of discarding them.
    /// </summary>
    public const string Editor = "editor";
    /// <summary>
    /// An isolated parallel task: a branch in its own worktree. A binding like <see cref="Widget"/> —
    /// the payload carries host-side paths and the branch; status and diff are re-derived, and a
    /// worktree that has vanished is shown as missing, never deleted.
    /// </summary>
    public const string Task = "task";
    /// <summary>An open file-viewer overlay. The payload carries the path; content is re-read.</summary>
    public const string Viewer = "viewer";
    /// <summary>
    /// A browser panel. A binding like <see cref="Widget"/>: the payload carries the address and
    /// nothing else; the page is loaded again on restore. Not a session.
    /// </summary>
    public const string Browser = "browser";
    /// <summary>
    /// The desktop's notice column. A binding like <see cref="Widget"/>: the payload names the host and
    /// the notice id; the notice is re-read from that host's queue, and one no longer posted is shown
    /// as gone. One per desktop. Not a session.
    /// </summary>
    public const string Notice = "notice";
    /// <summary>The desktop's split: its payload is the pane tree (pane-layout.ts). One per desktop. Not a session.</summary>
    public const string Panes = "panes";

    /// <summary>
    /// True for kinds that name a live server-side session, and so must be verified against the
    /// daemon before being restored. A widget panel has nothing to verify — it is a binding, and
    /// re-establishing it cannot fail in a way that means "this is gone".
    /// </summary>
    public static bool IsSession(string kind) => kind is Pty or Acp or Copilot or Claude;
}

/// <summary>
/// A connection history entry for reconnect suggestions.
/// </summary>
public sealed record ConnectionHistoryEntry
{
    public long Id { get; init; }
    public string? ConnectionProfileId { get; init; }
    public required string SourceKind { get; init; }
    public string? SourceUri { get; init; }
    public string? Cwd { get; init; }
    public string? Command { get; init; }
    public DateTime UsedAt { get; init; }
}

/// <summary>
/// The database was written by a newer build than the one opening it. The message names both
/// versions and contains nothing but those numbers, so it is safe to surface to a user as-is.
/// </summary>
public sealed class SessionStoreSchemaTooNewException : InvalidOperationException
{
    public int StoredVersion { get; }
    public int SupportedVersion { get; }

    public SessionStoreSchemaTooNewException(int storedVersion, int supportedVersion)
        : base(
            $"Session database schema version {storedVersion} is newer than this build supports " +
            $"(version {supportedVersion}). Update BeagleTerm, or run this build under its own " +
            "instance (BEAGLETERM_INSTANCE) so it does not share the database.")
    {
        StoredVersion = storedVersion;
        SupportedVersion = supportedVersion;
    }

    /// <summary>The database itself is damaged or gone, and it is the newest good copy of it that a newer build wrote.</summary>
    internal SessionStoreSchemaTooNewException(SessionStoreSchemaTooNewException of, string copy)
        : base($"A file BeagleTerm needs is damaged or gone, and the newest good copy of it was written by a newer version of BeagleTerm: {copy}. " +
               "Update BeagleTerm, and it goes back to that copy. Nothing was changed.", of)
    {
        StoredVersion = of.StoredVersion;
        SupportedVersion = of.SupportedVersion;
    }

    private static readonly System.Text.RegularExpressions.Regex MessagePattern = new(
        @"Session database schema version (\d+) is newer than this build supports \(version (\d+)\)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Finds this exception's message in text that crossed a process boundary — a session server's
    /// startup log read back over SSH or wsl.exe — and recovers the two versions. Only the numbers
    /// come back, so the caller can tell the user without echoing anything else from the host.
    /// </summary>
    public static bool TryParse(string? text, out int storedVersion, out int supportedVersion)
    {
        storedVersion = supportedVersion = 0;
        if (string.IsNullOrEmpty(text)) return false;
        var m = MessagePattern.Match(text);
        return m.Success
            && int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out storedVersion)
            && int.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out supportedVersion);
    }
}
