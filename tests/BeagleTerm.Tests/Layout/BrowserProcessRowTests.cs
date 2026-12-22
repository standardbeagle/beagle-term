using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// A browser panel is a desktop process (type <c>browser</c>): a tile that splits, moves and docks
/// with the terminal machinery. Its row's command is the address the page is on, so it must follow a
/// navigation, move with the row, and never read as new work or name anything for a stop.
/// </summary>
public sealed class BrowserProcessRowTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"beagle-browser-row-{Guid.NewGuid():N}.db");
    private readonly SessionStore _store;

    public BrowserProcessRowTests() => _store = new SessionStore(TempStore.Migrated(_dbPath));

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static DesktopProcess Browser(string id, string desktopId, string url) => new()
    {
        Id = id, DesktopId = desktopId, Name = "localhost:5173", Type = DesktopStopNames.BrowserProcessType, Command = url,
    };

    private static ProcessSnapshot Row(LayoutSnapshot layout, string desktopId, string id) =>
        layout.Desktops.Single(d => d.Id == desktopId).Processes.Single(p => p.Id == id);

    [Fact]
    public void UpdateProcess_Command_FollowsANavigation_AndSurvivesAReopen()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        svc.AddProcess(a, Browser("browser-1", a, "http://localhost:5173/"));

        svc.UpdateProcess("browser-1", command: "http://localhost:5173/settings", name: "Settings");

        foreach (var layout in new[] { svc.ListDesktops(), new LayoutService(_store).ListDesktops() })
        {
            var row = Row(layout, a, "browser-1");
            Assert.Equal("http://localhost:5173/settings", row.Command);
            Assert.Equal("Settings", row.Name);
            Assert.Equal("browser", row.Type);
        }
    }

    [Fact]
    public void UpdateProcess_WithoutCommand_KeepsTheAddress()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        svc.AddProcess(a, Browser("browser-1", a, "http://localhost:5173/"));

        svc.UpdateProcess("browser-1", state: "backgrounded");
        svc.UpdateProcess("browser-1", command: "");

        Assert.Equal("http://localhost:5173/", Row(svc.ListDesktops(), a, "browser-1").Command);
    }

    [Fact]
    public void MoveProcess_TakesTheBrowserTileAndItsAddressToTheOtherDesktop()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        var b = svc.CreateDesktop("B", "desk-b");
        svc.AddProcess(a, Browser("browser-1", a, "http://localhost:5173/"));

        Assert.Equal(a, svc.MoveProcess("browser-1", b));

        var layout = new LayoutService(_store).ListDesktops();
        Assert.DoesNotContain(layout.Desktops.Single(d => d.Id == a).Processes, p => p.Id == "browser-1");
        Assert.Equal("http://localhost:5173/", Row(layout, b, "browser-1").Command);
    }

    [Fact]
    public void ABrowserTile_NamesNothingForAStop()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        svc.AddProcess(a, Browser("browser-1", a, "http://localhost:5173/"));
        var desktop = svc.ListDesktops().Desktops.Single(d => d.Id == a);

        Assert.Empty(DesktopStopNames.Named(desktop));
        Assert.Empty(DesktopStopNames.NamedForProcess("browser-1", "browser", null, null, desktop.Attachments));
    }

    [Fact]
    public void GainedWork_APageThatMovedOn_IsNotNewWork_ButANewTileIs()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        svc.AddProcess(a, Browser("browser-1", a, "http://localhost:5173/"));
        var seen = svc.ListDesktops().Desktops.Single(d => d.Id == a);

        svc.UpdateProcess("browser-1", command: "http://localhost:5173/other");
        Assert.False(DesktopStopNames.GainedWork(svc.ListDesktops().Desktops.Single(d => d.Id == a), seen));

        svc.AddProcess(a, Browser("browser-2", a, "http://localhost:3000/"));
        Assert.True(DesktopStopNames.GainedWork(svc.ListDesktops().Desktops.Single(d => d.Id == a), seen));
    }

    /// <summary>
    /// A viewer tile (a file or folder shown beside the terminal) is the same kind of row: its command
    /// is the path it shows and its session key the terminal whose host the file is on. A folder
    /// panel pointing its file panel at another file is not new work, and it names nothing for a stop.
    /// </summary>
    [Fact]
    public void AViewerTile_FollowsItsPath_NamesNothing_AndIsNotNewWorkWhenItMovesOn()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        svc.AddProcess(a, new DesktopProcess
        {
            Id = "viewer-1", DesktopId = a, Name = "take1.mp4", Type = DesktopStopNames.ViewerProcessType,
            Command = "/home/u/clips/take1.mp4", SessionKey = "term-1",
        });
        var seen = svc.ListDesktops().Desktops.Single(d => d.Id == a);

        svc.UpdateProcess("viewer-1", command: "/home/u/clips/take2.mp4", name: "take2.mp4");
        var now = new LayoutService(_store).ListDesktops().Desktops.Single(d => d.Id == a);
        var row = now.Processes.Single(p => p.Id == "viewer-1");

        Assert.Equal("/home/u/clips/take2.mp4", row.Command);
        Assert.Equal("term-1", row.SessionKey);
        Assert.False(DesktopStopNames.GainedWork(now, seen));
        Assert.Empty(DesktopStopNames.Named(now));
        Assert.Empty(DesktopStopNames.NamedForProcess("viewer-1", "viewer", "term-1", null, now.Attachments));
    }

    /// <summary>
    /// A panel tile (a panel peeled out of its pane's tabs — model pane-tabs) is a view too: its command is
    /// the tab key of what it shows and its session key the pane it came from. It runs nothing anywhere, so
    /// it names nothing for a stop and a shutdown never reads it as work it cannot place.
    /// </summary>
    [Fact]
    public void APanelTile_IsAWindowView_NamesNothing_AndIsNotNewWork()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        var seen = svc.ListDesktops().Desktops.Single(d => d.Id == a);
        svc.AddProcess(a, new DesktopProcess
        {
            Id = "panel-1", DesktopId = a, Name = "ai-usage", Type = DesktopStopNames.PanelProcessType,
            Command = "surface:p1:usage", SessionKey = "term-1",
        });
        var now = new LayoutService(_store).ListDesktops().Desktops.Single(d => d.Id == a);
        var row = now.Processes.Single(p => p.Id == "panel-1");

        Assert.Equal("panel", DesktopStopNames.PanelProcessType);
        Assert.True(DesktopStopNames.IsWindowView(row));
        Assert.Equal("term-1", row.SessionKey);
        Assert.Empty(DesktopStopNames.Named(now));
        Assert.Empty(DesktopStopNames.NamedForProcess("panel-1", "panel", "term-1", null, now.Attachments));
        var withPanel = new LayoutService(_store).ListDesktops().Desktops.Single(d => d.Id == a);
        Assert.False(DesktopStopNames.GainedWork(withPanel, withPanel));
    }

    [Fact]
    public void GainedWork_AnotherProcessWhoseCommandChanged_IsStillNewWork()
    {
        // The exemption is the browser's alone: a terminal row whose command changed is a different program.
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        svc.AddProcess(a, new DesktopProcess { Id = "tile", DesktopId = a, Name = "tile", Type = "pty", Command = "htop" });
        var seen = svc.ListDesktops().Desktops.Single(d => d.Id == a);

        svc.UpdateProcess("tile", command: "vim");

        Assert.True(DesktopStopNames.GainedWork(svc.ListDesktops().Desktops.Single(d => d.Id == a), seen));
    }
}
