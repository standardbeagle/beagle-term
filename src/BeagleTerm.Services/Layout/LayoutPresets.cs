namespace BeagleTerm.Layout;

/// <summary>
/// Pure constructors that turn an ordered surface list into a <see cref="CanvasLayout"/>.
/// Presets are just named tree builders over the same model the renderer walks.
/// </summary>
public static class LayoutPresets
{
    private static int _counter;
    private static string NextPaneId() => $"pane-{System.Threading.Interlocked.Increment(ref _counter):x}";

    /// <summary>The back-compat default: one pane hosting the desktop's stream surface.</summary>
    public static CanvasLayout BuildDefault(string streamSurfaceId)
    {
        var surface = new SurfaceRef(streamSurfaceId, "stream", streamSurfaceId, "tiled", "center");
        var pane = new PaneNode(NextPaneId(), surface);
        return new CanvasLayout("center", pane, pane.PaneId);
    }

    public static CanvasLayout Apply(string preset, IReadOnlyList<SurfaceRef> surfaces, string canvasId)
    {
        if (surfaces.Count == 0) return new CanvasLayout(canvasId, null, null);

        TileNode root = preset switch
        {
            "single" => Pane(surfaces[0]),
            "2-col" => Row(surfaces.Take(2).ToList()),
            "3-col" => Row(surfaces.Take(3).ToList()),
            "2x2" => Grid(surfaces.Take(4).ToList()),
            "main+stack" => MainStack(surfaces),
            _ => Pane(surfaces[0]), // unknown → single
        };
        return new CanvasLayout(canvasId, root, FirstPaneId(root));
    }

    private static PaneNode Pane(SurfaceRef s) => new(NextPaneId(), s);

    private static TileNode Row(IReadOnlyList<SurfaceRef> s) => Chain(s, "h");
    private static TileNode Col(IReadOnlyList<SurfaceRef> s) => Chain(s, "v");

    /// <summary>Right-leaning chain of N panes joined by splits of the given orientation.</summary>
    private static TileNode Chain(IReadOnlyList<SurfaceRef> s, string orientation)
    {
        if (s.Count == 1) return Pane(s[0]);
        TileNode node = Pane(s[^1]);
        for (var i = s.Count - 2; i >= 0; i--)
            node = new SplitNode(orientation, 1.0 / (s.Count - i), Pane(s[i]), node);
        return node;
    }

    private static TileNode Grid(IReadOnlyList<SurfaceRef> s)
    {
        if (s.Count <= 2) return Row(s);
        var topRow = Row(s.Take(2).ToList());
        var bottomRow = Row(s.Skip(2).Take(2).ToList());
        return new SplitNode("v", 0.5, topRow, bottomRow);
    }

    private static TileNode MainStack(IReadOnlyList<SurfaceRef> s)
    {
        if (s.Count == 1) return Pane(s[0]);
        var master = Pane(s[0]);
        var stack = Col(s.Skip(1).ToList());
        return new SplitNode("h", 0.6, master, stack);
    }

    private static string? FirstPaneId(TileNode? n) => n switch
    {
        PaneNode p => p.PaneId,
        SplitNode sp => FirstPaneId(sp.First),
        _ => null,
    };
}
