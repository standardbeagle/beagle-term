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
    DesktopLayout? Layout = null);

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
