using Xunit;
using BeagleTerm.Layout;

namespace BeagleTerm.Tests.Layout;

public class TileTreeOpsTests
{
    private static SurfaceRef Surf(string id, string kind) => new(id, kind, id, "tiled", "center");
    private static CanvasLayout SinglePane() =>
        new("center", new PaneNode("p1", Surf("s1", "stream")), "p1");

    [Fact]
    public void Split_AddsSecondPane_UnderSplitNode()
    {
        var canvas = SinglePane();
        var result = TileTreeOps.Split(canvas, "p1", "h", new PaneNode("p2", Surf("s2", "pty")));

        var split = Assert.IsType<SplitNode>(result.Root);
        Assert.Equal("h", split.Orientation);
        Assert.Equal("p1", Assert.IsType<PaneNode>(split.First).PaneId);
        Assert.Equal("p2", Assert.IsType<PaneNode>(split.Second).PaneId);
        Assert.Equal("p2", result.FocusedPaneId); // focus follows the new pane
    }

    [Fact]
    public void RemovePane_CollapsesSplit_IntoSurvivingSibling()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "v", new PaneNode("p2", Surf("s2", "pty")));
        var result = TileTreeOps.RemovePane(canvas, "p2");

        var pane = Assert.IsType<PaneNode>(result.Root);
        Assert.Equal("p1", pane.PaneId);
        Assert.Equal("p1", result.FocusedPaneId);
    }

    [Fact]
    public void RemovePane_LastPane_LeavesEmptyCanvas()
    {
        var result = TileTreeOps.RemovePane(SinglePane(), "p1");
        Assert.Null(result.Root);
        Assert.Null(result.FocusedPaneId);
    }

    [Fact]
    public void Resize_ClampsRatio_Between_0p1_And_0p9()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "h", new PaneNode("p2", Surf("s2", "pty")));
        var grown = TileTreeOps.Resize(canvas, "p1", +5.0); // absurd delta
        var split = Assert.IsType<SplitNode>(grown.Root);
        Assert.True(split.Ratio <= 0.9);
    }

    [Fact]
    public void FocusCycle_MovesNext_AndWrapsAround()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "h", new PaneNode("p2", Surf("s2", "pty")));
        // focus currently p2 (the new pane). next wraps to p1.
        var next = TileTreeOps.FocusCycle(canvas, +1);
        Assert.Equal("p1", next.FocusedPaneId);
    }

    [Fact]
    public void Zoom_MarksSurfaceFull_Restore_MarksTiled()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "h", new PaneNode("p2", Surf("s2", "pty")));
        var zoomed = TileTreeOps.Zoom(canvas, "p2");
        Assert.Contains(Panes(zoomed.Root), p => p.PaneId == "p2" && p.Surface.State == "full");

        var restored = TileTreeOps.Restore(zoomed);
        Assert.All(Panes(restored.Root), p => Assert.Equal("tiled", p.Surface.State));
    }

    private static IEnumerable<PaneNode> Panes(TileNode? n) => n switch
    {
        PaneNode p => new[] { p },
        SplitNode s => Panes(s.First).Concat(Panes(s.Second)),
        _ => Enumerable.Empty<PaneNode>(),
    };
}
