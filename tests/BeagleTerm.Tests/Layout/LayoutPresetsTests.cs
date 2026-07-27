using Xunit;
using BeagleTerm.Layout;

namespace BeagleTerm.Tests.Layout;

public class LayoutPresetsTests
{
    private static List<SurfaceRef> Surfaces(int n) =>
        Enumerable.Range(1, n).Select(i => new SurfaceRef($"s{i}", "pty", $"r{i}", "tiled", "center")).ToList();

    [Fact]
    public void BuildDefault_ProducesSinglePane_WithStreamSurface()
    {
        var canvas = LayoutPresets.BuildDefault("stream-surface-1");
        var pane = Assert.IsType<PaneNode>(canvas.Root);
        Assert.Equal("stream", pane.Surface.SurfaceKind);
        Assert.Equal("stream-surface-1", pane.Surface.SurfaceId);
        Assert.Equal(pane.PaneId, canvas.FocusedPaneId);
    }

    [Fact]
    public void Single_CollapsesToFirstSurface()
    {
        var canvas = LayoutPresets.Apply("single", Surfaces(3), "center");
        Assert.IsType<PaneNode>(canvas.Root);
    }

    [Fact]
    public void TwoCol_ProducesTwoHorizontalPanes()
    {
        var canvas = LayoutPresets.Apply("2-col", Surfaces(2), "center");
        var split = Assert.IsType<SplitNode>(canvas.Root);
        Assert.Equal("h", split.Orientation);
        Assert.IsType<PaneNode>(split.First);
        Assert.IsType<PaneNode>(split.Second);
    }

    [Fact]
    public void MainStack_FirstSurfaceIsMaster_RestStacked()
    {
        var canvas = LayoutPresets.Apply("main+stack", Surfaces(3), "center");
        var split = Assert.IsType<SplitNode>(canvas.Root);
        Assert.Equal("h", split.Orientation);
        // master is the first surface as a single pane
        Assert.Equal("s1", Assert.IsType<PaneNode>(split.First).Surface.SurfaceId);
        // stack side contains the remaining surfaces (nested v-splits)
        Assert.IsType<SplitNode>(split.Second);
    }

    [Fact]
    public void Apply_UnknownPreset_FallsBackToSingle()
    {
        var canvas = LayoutPresets.Apply("nonsense", Surfaces(2), "center");
        Assert.IsType<PaneNode>(canvas.Root);
    }

    [Fact]
    public void Apply_EmptySurfaces_ReturnsEmptyCanvas()
    {
        var canvas = LayoutPresets.Apply("2-col", new List<SurfaceRef>(), "center");
        Assert.Null(canvas.Root);
    }
}
