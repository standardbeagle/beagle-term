namespace BeagleTerm.Layout;

/// <summary>
/// Pure, immutable operations over a <see cref="CanvasLayout"/> tile tree.
/// Every method returns a new canvas; inputs are never mutated.
///
/// NOTE: <see cref="FocusCycle"/> walks panes in tree order. True spatial
/// direction (H/J/K/L) needs rendered geometry and is resolved in Phase 2;
/// Phase 1 ships tree-order cycling only.
/// </summary>
public static class TileTreeOps
{
    public static CanvasLayout Split(CanvasLayout canvas, string paneId, string orientation, PaneNode newPane)
    {
        if (canvas.Root is null)
            return canvas with { Root = newPane, FocusedPaneId = newPane.PaneId };

        var root = Replace(canvas.Root, paneId, existing =>
            new SplitNode(orientation, 0.5, existing, newPane));
        return canvas with { Root = root, FocusedPaneId = newPane.PaneId };
    }

    public static CanvasLayout RemovePane(CanvasLayout canvas, string paneId)
    {
        if (canvas.Root is null) return canvas;

        if (canvas.Root is PaneNode p && p.PaneId == paneId)
            return canvas with { Root = null, FocusedPaneId = null };

        var root = RemoveRec(canvas.Root, paneId);
        var focus = canvas.FocusedPaneId == paneId ? FirstPaneId(root) : canvas.FocusedPaneId;
        return canvas with { Root = root, FocusedPaneId = focus };
    }

    public static CanvasLayout Resize(CanvasLayout canvas, string paneId, double delta)
    {
        if (canvas.Root is null) return canvas;
        var root = ResizeRec(canvas.Root, paneId, delta, out _);
        return canvas with { Root = root };
    }

    public static CanvasLayout FocusCycle(CanvasLayout canvas, int dir)
    {
        var ids = PaneIds(canvas.Root).ToList();
        if (ids.Count == 0) return canvas;
        var cur = canvas.FocusedPaneId is null ? 0 : ids.IndexOf(canvas.FocusedPaneId);
        if (cur < 0) cur = 0;
        var next = ((cur + dir) % ids.Count + ids.Count) % ids.Count;
        return canvas with { FocusedPaneId = ids[next] };
    }

    public static CanvasLayout Zoom(CanvasLayout canvas, string paneId) =>
        canvas with { Root = SetState(canvas.Root, paneId, "full"), FocusedPaneId = paneId };

    public static CanvasLayout Restore(CanvasLayout canvas) =>
        canvas with { Root = SetStateAll(canvas.Root, "tiled") };

    // -- helpers --------------------------------------------------------------

    private static TileNode Replace(TileNode node, string paneId, Func<PaneNode, TileNode> f) => node switch
    {
        PaneNode p when p.PaneId == paneId => f(p),
        SplitNode s => s with { First = Replace(s.First, paneId, f), Second = Replace(s.Second, paneId, f) },
        _ => node,
    };

    private static TileNode RemoveRec(TileNode node, string paneId)
    {
        if (node is SplitNode s)
        {
            if (s.First is PaneNode fp && fp.PaneId == paneId) return s.Second;
            if (s.Second is PaneNode sp && sp.PaneId == paneId) return s.First;
            return s with { First = RemoveRec(s.First, paneId), Second = RemoveRec(s.Second, paneId) };
        }
        return node;
    }

    private static TileNode ResizeRec(TileNode node, string paneId, double delta, out bool found)
    {
        if (node is PaneNode p) { found = p.PaneId == paneId; return node; }
        var s = (SplitNode)node;
        var first = ResizeRec(s.First, paneId, delta, out var inFirst);
        if (inFirst)
        {
            found = true;
            return s with { First = first, Ratio = Math.Clamp(s.Ratio + delta, 0.1, 0.9) };
        }
        var second = ResizeRec(s.Second, paneId, delta, out var inSecond);
        if (inSecond)
        {
            found = true;
            return s with { Second = second, Ratio = Math.Clamp(s.Ratio - delta, 0.1, 0.9) };
        }
        found = false;
        return s with { First = first, Second = second };
    }

    private static TileNode? SetState(TileNode? node, string paneId, string state) => node switch
    {
        PaneNode p when p.PaneId == paneId => p with { Surface = p.Surface with { State = state } },
        SplitNode s => s with { First = SetState(s.First, paneId, state)!, Second = SetState(s.Second, paneId, state)! },
        _ => node,
    };

    private static TileNode? SetStateAll(TileNode? node, string state) => node switch
    {
        PaneNode p => p with { Surface = p.Surface with { State = state } },
        SplitNode s => s with { First = SetStateAll(s.First, state)!, Second = SetStateAll(s.Second, state)! },
        _ => node,
    };

    private static string? FirstPaneId(TileNode? n) => PaneIds(n).FirstOrDefault();

    private static IEnumerable<string> PaneIds(TileNode? n) => n switch
    {
        PaneNode p => new[] { p.PaneId },
        SplitNode s => PaneIds(s.First).Concat(PaneIds(s.Second)),
        _ => Enumerable.Empty<string>(),
    };
}
