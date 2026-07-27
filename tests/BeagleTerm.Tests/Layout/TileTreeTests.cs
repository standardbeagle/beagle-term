using Xunit;
using BeagleTerm.Layout;

namespace BeagleTerm.Tests.Layout;

public class TileTreeTests
{
    private static DesktopLayout Sample()
    {
        var stream = new PaneNode("p1", new SurfaceRef("s1", "stream", "exec1", "tiled", "center"));
        var pty = new PaneNode("p2", new SurfaceRef("s2", "pty", "sess1", "tiled", "center"));
        var split = new SplitNode("h", 0.6, stream, pty);
        var center = new CanvasLayout("center", split, "p1");
        return new DesktopLayout(
            new CanvasLayout("left", null, null),
            center,
            new CanvasLayout("right", null, null),
            new List<SurfaceRef>(),
            "center");
    }

    [Fact]
    public void Serialize_Then_Deserialize_RoundTrips()
    {
        var original = Sample();
        var json = LayoutJson.Serialize(original);
        var restored = LayoutJson.Deserialize(json);

        Assert.NotNull(restored);
        var split = Assert.IsType<SplitNode>(restored!.Center.Root);
        Assert.Equal("h", split.Orientation);
        Assert.Equal(0.6, split.Ratio, 3);
        var left = Assert.IsType<PaneNode>(split.First);
        Assert.Equal("stream", left.Surface.SurfaceKind);
        Assert.Equal("center", restored.FocusedCanvasId);
        Assert.Equal("p1", restored.Center.FocusedPaneId);
    }

    [Fact]
    public void Deserialize_NullOrEmpty_ReturnsNull()
    {
        Assert.Null(LayoutJson.Deserialize(null));
        Assert.Null(LayoutJson.Deserialize(""));
    }
}
