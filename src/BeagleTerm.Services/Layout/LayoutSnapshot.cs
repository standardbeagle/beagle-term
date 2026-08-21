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
    // Live PTY sessions this desktop displays inline (inside execution blocks
    // rather than as desktop processes). Restore reattaches these; without them a
    // reload dropped every inline terminal even though the session server still
    // owned the session.
    IReadOnlyList<PtyAttachmentSnapshot>? PtySessions = null,
    // Agent chats (/acp, Copilot) this desktop displays as overlays. Same reason as PtySessions
    // and deliberately a SEPARATE list: the two are restored down different paths (a PTY is
    // reattached in the process id-space, an agent chat via acp:attach), and one list the
    // frontend had to re-sort by kind would put that dispatch in the renderer.
    IReadOnlyList<AgentAttachmentSnapshot>? AgentSessions = null);

/// <summary>
/// A server-owned PTY session an inline execution block is attached to.
/// <c>SessionId</c> is a <c>process:*</c> id (the session-manager process
/// id-space), NOT a <c>pty:*</c> session id — see
/// <c>reference_bridge_reconcile_two_id_spaces</c>.
/// </summary>
public sealed record PtyAttachmentSnapshot(
    string SessionId,
    string? OwnerProcessId,
    string Command,
    string? SourceKind,
    string? SourceUri,
    // Which daemon owned it. Restore compares this against the daemon it reaches to tell a
    // session that exited on its own from one a daemon restart killed; null means unknown.
    string? DaemonInstanceId = null);

/// <summary>
/// A server-owned agent chat session an overlay is attached to. <c>SessionId</c> is the id the
/// agent RPC surface names the chat by (<c>acp.*</c> / <c>copilot.*</c>), and <c>Kind</c> says
/// which surface — restore must ask the right one, since neither knows the other's ids.
/// </summary>
public sealed record AgentAttachmentSnapshot(
    string SessionId,
    string Kind,
    string? OwnerProcessId,
    string Command,
    string? SourceKind,
    string? SourceUri,
    string? DaemonInstanceId = null);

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
    int SortOrder);

/// <summary>
/// Inbound process description for bulk <see cref="LayoutService.ReplaceLayout"/>.
/// </summary>
public sealed record DesktopInput(
    string Id,
    string Name,
    IReadOnlyList<BeagleTerm.Store.DesktopProcess> Processes);
