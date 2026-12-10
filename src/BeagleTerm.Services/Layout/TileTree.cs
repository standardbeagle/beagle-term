using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Layout;

/// <summary>A tileable surface reference (the leaf payload of the layout tree).</summary>
public sealed record SurfaceRef(
    string SurfaceId,
    string SurfaceKind,   // stream | pty | bgproc | job | aichat | viewer | widget
    string Ref,           // sessionId / processId / executionId / viewerId / chatId / streamId
    string State,         // tiled | full   (docked surfaces live in DesktopLayout.Dock)
    string HomeCanvasId); // left | center | right

/// <summary>Base type of a tile tree node. Discriminated by "kind" in JSON.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SplitNode), "split")]
[JsonDerivedType(typeof(PaneNode), "pane")]
public abstract record TileNode;

/// <summary>An internal node: two children laid out side-by-side ('h') or stacked ('v').</summary>
public sealed record SplitNode(
    string Orientation,   // h | v
    double Ratio,         // 0..1, size of First
    TileNode First,
    TileNode Second) : TileNode;

/// <summary>A leaf node hosting one surface.</summary>
public sealed record PaneNode(
    string PaneId,
    SurfaceRef Surface) : TileNode;

/// <summary>One canvas (left/center/right) with its tile tree and focused pane.</summary>
public sealed record CanvasLayout(
    string Id,            // left | center | right
    TileNode? Root,       // null == empty canvas
    string? FocusedPaneId);

/// <summary>
/// The full per-desktop layout: three canvases, a dock list, focus, and the dock's columns
/// (<see cref="DockColumns"/>; null = never set = the default single preview column).
/// </summary>
public sealed record DesktopLayout(
    CanvasLayout Left,
    CanvasLayout Center,
    CanvasLayout Right,
    IReadOnlyList<SurfaceRef> Dock,
    string FocusedCanvasId,
    IReadOnlyList<DockColumn>? DockColumns = null);

/// <summary>(De)serialization for the per-desktop layout blob stored in SQLite.</summary>
public static class LayoutJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(DesktopLayout layout) => JsonSerializer.Serialize(layout, Options);

    public static DesktopLayout? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<DesktopLayout>(json!, Options); }
        catch (JsonException) { return null; }
    }
}
