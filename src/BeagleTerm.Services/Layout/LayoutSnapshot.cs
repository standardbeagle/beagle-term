using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>
/// Serialization-friendly snapshot of the full desktop layout. Field names map
/// directly to the <c>desktop:layout</c> wire payload the frontend renders.
/// </summary>
public sealed record LayoutSnapshot(
    IReadOnlyList<DesktopSnapshot> Desktops,
    string? ActiveDesktopId);

public sealed record DesktopSnapshot(
    string Id,
    string Name,
    int SortOrder,
    bool IsActive,
    string? ForegroundProcessId,
    DateTime CreatedAt,
    IReadOnlyList<ProcessSnapshot> Processes,
    // NEW (extended canvas, Phase 1): the per-desktop tile layout — canvases,
    // trees, dock, focus. Optional so existing 7-arg construction keeps compiling
    // and pre-migration consumers ignore it. Null only during the migration window;
    // LayoutService always populates it via EnsureLayout.
    DesktopLayout? Layout = null,
    // Everything this desktop displays that is not one of its Processes: inline PTYs, agent
    // chats, widget panels. One list, discriminated by Kind.
    //
    // This was two lists (PtySessions, AgentSessions) on the argument that restoring them takes
    // different paths and a single list would push that dispatch into the renderer. The dispatch
    // is real, but it is one `switch (kind)` at the top of restore — not renderer work — and the
    // split cost a parallel snapshot type, a parallel wire array, a parallel message pair and a
    // parallel store call for each kind. The third kind is what made that arithmetic obvious.
    IReadOnlyList<AttachmentSnapshot>? Attachments = null,
    // When this desktop stopped being a tab, or null while it is one. The GUI renders attached
    // desktops as tabs and detached ones in the reconnect list; the timestamp is what lets that
    // list say how long ago.
    DateTime? DetachedAt = null,
    // What was live and blocked in it when it was closed, by kind ("closed 2h ago · 1 agent was
    // working"). Null while it is a tab, and for a desktop detached before this was recorded.
    DesktopCloseSummary? CloseSummary = null,
    // The dock's columns, in order (DockColumns.Resolve: never empty from this daemon). A process's
    // Placement.Column names one; null or a column not listed is the first. Null from a daemon that
    // predates columns, which a reader takes as DockColumns.Default.
    IReadOnlyList<DockColumn>? DockColumns = null,
    // No console at all (its shells all ended, or an older build made it with terminal tiles only): restore
    // makes a fresh CLI on this computer's default shell (CliRoles). False from a daemon that predates the CLI.
    bool NeedsCli = false,
    // The desktop's home machine (DesktopHomeHost): `local` or the first terminal's source URI; null for a desktop that
    // has never held a terminal, and from a daemon that predates it (the window then derives it as it used to).
    string? HomeHostKey = null,
    // The layout file it was opened from (docs/features/desktop-layouts.md); null for any other desktop.
    OpenedLayout? OpenedLayout = null);

/// <summary>
/// Something a desktop displays that is not one of its processes, projected for the wire.
///
/// <para>
/// <c>Id</c> is the session id for kinds that name a session — for <c>pty</c> that is a
/// <c>process:*</c> id (the session-manager process id-space), NOT a <c>pty:*</c> session id, see
/// <c>reference_bridge_reconcile_two_id_spaces</c>; for an agent chat it is the id the agent RPC
/// surface names the chat by. For kinds that are not sessions it is an opaque id the frontend
/// minted.
/// </para>
///
/// <para>
/// <c>Kind</c> is what tells restore which path to take, and it is never inferred: a row sent down
/// another kind's path is looked up in an id-space that does not contain it, comes back
/// "not found", and is silently dropped.
/// </para>
/// </summary>
public sealed record AttachmentSnapshot(
    string Id,
    string Kind,
    string? OwnerProcessId,
    string? Command,
    string? SourceKind,
    string? SourceUri,
    // Which daemon owned it. Restore compares this against the daemon it reaches to tell a
    // session that exited on its own from one a daemon restart killed; null means unknown, and
    // is also the normal value for kinds that own no daemon resource.
    string? DaemonInstanceId = null,
    // Kind-specific state, as a raw JSON object string. Opaque here on purpose: the layout does
    // not need to understand a kind to persist and return it, and every kind that has taught the
    // layout about its own fields has left a column behind that is null for all the others.
    string? Payload = null);

public sealed record ProcessSnapshot(
    string Id,
    string Name,
    string Type,
    string? Command,
    string? ConnectionProfileId,
    string? SourceKind,
    string? SourceUri,
    string? Cwd,
    string State,
    bool IsForeground,
    int SortOrder,
    // A desktop-level PTY's daemon linkage — the `process.*` id it runs under, the daemon that
    // owned it, and the session key it was spawned under. Restore verifies the PTY against the
    // daemon with these exactly as it verifies an inline PTY attachment. Null for PowerShell
    // processes and for rows recorded before these existed (restore keeps those as inert tiles).
    string? DaemonProcessId = null,
    string? DaemonInstanceId = null,
    string? SessionKey = null,
    // The argv a desktop-level PTY was started with, so a restart relaunches the same thing.
    // Null when none was recorded.
    IReadOnlyList<string>? Args = null,
    // Pane or drawer, and a pinned size. Null = never placed = a pane. Lives here, on the desktop
    // that owns the process, so the CLI can dock from any host (it was a GUI preference).
    ProcessPlacement? Placement = null,
    // The tags the daemon mirrored onto the row (docs/features/events.md). Null = none.
    IReadOnlyList<string>? Tags = null,
    // Where Name came from: "user" (chosen) or "auto" (the launch line). Null for an older row.
    string? NameSource = null,
    // Where the process was last seen working (ProcessPlaces): JSON the window recorded. Null = never.
    string? Place = null,
    // What this row is to the desktop's one CLI (CliRoles): "cli", "machine-shell", or null for
    // anything that is not a console. Decided by the desktop owner's daemon; the window renders it.
    string? Role = null,
    // For a machine shell: the CLI it belongs to.
    string? ConsoleOf = null,
    // For the CLI: its machines (sticky numbers), target and shell. Null until it has any.
    ConsoleSettings? Console = null,
    // The command a terminal from a layout file waits with until the user starts it, program first. Args is null while it waits.
    IReadOnlyList<string>? Waiting = null);
