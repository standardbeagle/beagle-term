using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Restore carries where each process sits (its placement, dock column included) and the desktop's
/// dock columns, so a reload draws the same columns another window sees through desktop.changed.
/// </summary>
public sealed class LayoutWireDockColumnsTests
{
    [Fact]
    public void RestoredPayload_CarriesPlacementColumn_AndDockColumns()
    {
        var process = new ProcessSnapshot("p1", "shell", "pty", null, null, null, null, null, "running", false, 0,
            Placement: new ProcessPlacement(ProcessPlacement.Drawer, Column: "icons"));
        var desktop = new DesktopSnapshot("d1", "Desk", 0, true, null, DateTime.UtcNow, [process],
            DockColumns: [new DockColumn("main", DockColumns.Preview), new DockColumn("icons", DockColumns.Compact)]);

        var json = JsonSerializer.SerializeToElement(LayoutWire.ToRestoredPayload(new LayoutSnapshot([desktop], "d1")));
        var d = json.GetProperty("desktops")[0];

        var placement = d.GetProperty("processes")[0].GetProperty("placement");
        Assert.Equal("drawer", placement.GetProperty("kind").GetString());
        Assert.Equal("icons", placement.GetProperty("column").GetString());
        Assert.Equal("compact", d.GetProperty("dockColumns")[1].GetProperty("type").GetString());
    }

    [Fact]
    public void RestoredPayload_ANeverPlacedProcess_HasNoPlacement()
    {
        var process = new ProcessSnapshot("p1", "shell", "pty", null, null, null, null, null, "running", false, 0);
        var desktop = new DesktopSnapshot("d1", "Desk", 0, true, null, DateTime.UtcNow, [process]);
        var d = JsonSerializer.SerializeToElement(LayoutWire.ToRestoredPayload(new LayoutSnapshot([desktop], "d1")))
            .GetProperty("desktops")[0];
        Assert.Equal(JsonValueKind.Null, d.GetProperty("processes")[0].GetProperty("placement").ValueKind);
    }
}
