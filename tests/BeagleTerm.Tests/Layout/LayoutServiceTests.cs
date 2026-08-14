using Xunit;
using BeagleTerm.Layout;
using BeagleTerm.Store;

namespace BeagleTerm.Tests.Layout;

public class LayoutServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private SessionStore _store;

    public LayoutServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"beagleterm-layout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "sessions.db");
        _store = new SessionStore(_dbPath);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static DesktopProcess Proc(string id, string desktopId, string type = "powershell",
        bool foreground = false) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = id,
        Type = type,
        IsForeground = foreground,
    };

    // -- Extended canvas layout (Phase 1) -------------------------------------

    [Fact]
    public void GetLayout_DefaultDesktop_HasSingleStreamCanvas()
    {
        var svc = new LayoutService(_store);
        var layout = svc.GetLayout().Desktops[0].Layout;

        Assert.NotNull(layout);
        var pane = Assert.IsType<PaneNode>(layout!.Center.Root);
        Assert.Equal("stream", pane.Surface.SurfaceKind);
        Assert.Null(layout.Left.Root);
        Assert.Null(layout.Right.Root);
        Assert.Equal("center", layout.FocusedCanvasId);
    }

    [Fact]
    public void DesktopLayout_PersistsAndReloads()
    {
        var svc = new LayoutService(_store);
        var desktopId = svc.GetLayout().Desktops[0].Id;
        var streamSurfaceId = svc.GetLayout().Desktops[0].Layout!.Center.Root is PaneNode p
            ? p.Surface.SurfaceId : "";

        // simulate restart: new service over the same store
        var svc2 = new LayoutService(_store);
        var reloaded = svc2.GetLayout().Desktops.Single(d => d.Id == desktopId).Layout;

        Assert.NotNull(reloaded);
        var pane = Assert.IsType<PaneNode>(reloaded!.Center.Root);
        Assert.Equal(streamSurfaceId, pane.Surface.SurfaceId); // same stream surface id survived
    }

    [Fact]
    public void ExistingProcessBehavior_Unchanged()
    {
        // back-compat guard: the flat process list still works exactly as before
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("proc-1", d, foreground: true));

        var snap = svc.GetLayout().Desktops.Single(x => x.Id == d);
        Assert.Single(snap.Processes);
        Assert.Equal("proc-1", snap.ForegroundProcessId);
    }

    // -- Bootstrapping --------------------------------------------------------

    [Fact]
    public void GetLayout_OnFreshStore_CreatesOneDefaultDesktop()
    {
        var svc = new LayoutService(_store);
        var layout = svc.GetLayout();

        Assert.Single(layout.Desktops);
        Assert.Equal("Desktop 1", layout.Desktops[0].Name);
        Assert.True(layout.Desktops[0].IsActive);
        Assert.Equal(layout.Desktops[0].Id, layout.ActiveDesktopId);
    }

    [Fact]
    public void GetLayout_DefaultDesktop_IsPersisted()
    {
        var svc = new LayoutService(_store);
        var id = svc.GetLayout().Desktops[0].Id;

        var fromStore = _store.GetAllDesktops();
        Assert.Single(fromStore);
        Assert.Equal(id, fromStore[0].Id);
    }

    // -- Desktop CRUD ---------------------------------------------------------

    [Fact]
    public void CreateDesktop_AddsAndActivates()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout(); // ensure default
        var newId = svc.CreateDesktop("Work");

        var layout = svc.GetLayout();
        Assert.Equal(2, layout.Desktops.Count);
        Assert.Equal(newId, layout.ActiveDesktopId);
        Assert.True(layout.Desktops.Single(d => d.Id == newId).IsActive);
    }

    [Fact]
    public void CreateDesktop_NullName_AutoNames()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        svc.CreateDesktop(null);
        var layout = svc.GetLayout();
        Assert.Contains(layout.Desktops, d => d.Name == "Desktop 2");
    }

    [Fact]
    public void CloseDesktop_RemovesAndPicksNewActive()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("Second");

        svc.CloseDesktop(second);

        var layout = svc.GetLayout();
        Assert.Single(layout.Desktops);
        Assert.Equal(first, layout.ActiveDesktopId);
    }

    [Fact]
    public void CloseDesktop_LastDesktop_RecreatesDefault()
    {
        var svc = new LayoutService(_store);
        var only = svc.GetLayout().Desktops[0].Id;

        svc.CloseDesktop(only);

        var layout = svc.GetLayout();
        Assert.Single(layout.Desktops);
        Assert.NotEqual(only, layout.Desktops[0].Id);
        Assert.Equal(layout.Desktops[0].Id, layout.ActiveDesktopId);
    }

    [Fact]
    public void RenameDesktop_ChangesName()
    {
        var svc = new LayoutService(_store);
        var id = svc.GetLayout().Desktops[0].Id;
        svc.RenameDesktop(id, "Renamed");
        Assert.Equal("Renamed", svc.GetLayout().Desktops[0].Name);
    }

    [Fact]
    public void ReorderDesktop_MovesToNewIndex()
    {
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var b = svc.CreateDesktop("B");
        var c = svc.CreateDesktop("C");

        // Order is [a, b, c]. Move index 0 -> 2  => [b, c, a]
        svc.ReorderDesktop(0, 2);

        var ordered = svc.GetLayout().Desktops.Select(d => d.Id).ToList();
        Assert.Equal(new[] { b, c, a }, ordered);
        Assert.Equal(new[] { 0, 1, 2 }, svc.GetLayout().Desktops.Select(d => d.SortOrder).ToArray());
    }

    [Fact]
    public void SetActiveDesktop_ChangesActive()
    {
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var b = svc.CreateDesktop("B");
        svc.SetActiveDesktop(a);
        Assert.Equal(a, svc.GetLayout().ActiveDesktopId);
    }

    // -- Process membership ---------------------------------------------------

    [Fact]
    public void AddProcess_AddsToDesktopAndSetsForeground()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;

        svc.AddProcess(d, Proc("p1", d));

        var desktop = svc.GetLayout().Desktops[0];
        Assert.Single(desktop.Processes);
        Assert.Equal("p1", desktop.ForegroundProcessId);
        Assert.True(desktop.Processes[0].IsForeground);
    }

    [Fact]
    public void AddProcess_SameId_MovesBetweenDesktops()
    {
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var b = svc.CreateDesktop("B");

        svc.AddProcess(a, Proc("p1", a));
        svc.AddProcess(b, Proc("p1", b));

        var layout = svc.GetLayout();
        Assert.Empty(layout.Desktops.Single(x => x.Id == a).Processes);
        Assert.Single(layout.Desktops.Single(x => x.Id == b).Processes);
    }

    [Fact]
    public void RemoveProcess_RemovesAndReassignsForeground()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));
        svc.SetForeground(d, "p1");

        svc.RemoveProcess("p1");

        var desktop = svc.GetLayout().Desktops[0];
        Assert.Single(desktop.Processes);
        Assert.Equal("p2", desktop.ForegroundProcessId);
    }

    [Fact]
    public void SetForeground_ChangesForeground()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));

        svc.SetForeground(d, "p2");

        Assert.Equal("p2", svc.GetLayout().Desktops[0].ForegroundProcessId);
    }

    [Fact]
    public void UpdateProcess_ChangesState()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));

        svc.UpdateProcess("p1", state: "exited", pid: 4242);

        var p = svc.GetLayout().Desktops[0].Processes[0];
        Assert.Equal("exited", p.State);
    }

    // -- Events ---------------------------------------------------------------

    [Fact]
    public void Mutations_RaiseLayoutChanged()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        LayoutSnapshot? last = null;
        svc.LayoutChanged += (_, s) => last = s;

        svc.CreateDesktop("X");

        Assert.NotNull(last);
        Assert.Contains(last!.Desktops, d => d.Name == "X");
    }

    // -- Durability -----------------------------------------------------------

    [Fact]
    public void Layout_SurvivesReload()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.RenameDesktop(d, "Persisted");
        svc.AddProcess(d, Proc("p1", d, type: "pty"));
        var second = svc.CreateDesktop("Second");
        svc.SetActiveDesktop(second);

        // Reopen the store + service to simulate an app restart.
        _store.Dispose();
        _store = new SessionStore(_dbPath);
        var reloaded = new LayoutService(_store);

        var layout = reloaded.GetLayout();
        Assert.Equal(2, layout.Desktops.Count);
        Assert.Equal("Persisted", layout.Desktops.Single(x => x.Id == d).Name);
        Assert.Equal(second, layout.ActiveDesktopId);
        var proc = layout.Desktops.Single(x => x.Id == d).Processes.Single();
        Assert.Equal("pty", proc.Type);
        Assert.True(proc.IsForeground);
    }

    [Fact]
    public void ReplaceLayout_OverwritesEverything()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        svc.CreateDesktop("ToBeReplaced");

        var inputs = new List<DesktopInput>
        {
            new("d-new", "Fresh", new List<DesktopProcess> { Proc("px", "d-new", foreground: true) }),
        };
        svc.ReplaceLayout(inputs, "d-new");

        var layout = svc.GetLayout();
        Assert.Single(layout.Desktops);
        Assert.Equal("Fresh", layout.Desktops[0].Name);
        Assert.Equal("d-new", layout.ActiveDesktopId);
        Assert.Equal("px", layout.Desktops[0].ForegroundProcessId);
    }

    // -- Inline PTY reattach records ------------------------------------------

    [Fact]
    public void RecordPtySession_SurvivesRestart_SoRestoreCanReattach()
    {
        var svc = new LayoutService(_store);
        var desktopId = svc.GetLayout().Desktops[0].Id;

        svc.RecordPtySession(desktopId, "proc-77", "top", "owner-1", "wsl", "wsl://Ubuntu-24.04");

        // Simulate a GUI restart: a fresh service over the same store.
        var reloaded = new LayoutService(_store).GetLayout()
            .Desktops.Single(d => d.Id == desktopId);

        var attachment = Assert.Single(reloaded.PtySessions!);
        Assert.Equal("proc-77", attachment.SessionId);
        Assert.Equal("top", attachment.Command);
        Assert.Equal("owner-1", attachment.OwnerProcessId);
        Assert.Equal("wsl", attachment.SourceKind);
        Assert.Equal("wsl://Ubuntu-24.04", attachment.SourceUri);
    }

    [Fact]
    public void ForgetPtySession_RemovesIt_SoADeadPtyIsNotResurrected()
    {
        var svc = new LayoutService(_store);
        var desktopId = svc.GetLayout().Desktops[0].Id;
        svc.RecordPtySession(desktopId, "proc-77", "top", null, "ssh", "workspace://host");

        svc.ForgetPtySession("proc-77");

        Assert.Empty(new LayoutService(_store).GetLayout()
            .Desktops.Single(d => d.Id == desktopId).PtySessions!);
    }

    [Fact]
    public void RecordPtySession_IsIdempotentPerSession()
    {
        var svc = new LayoutService(_store);
        var desktopId = svc.GetLayout().Desktops[0].Id;

        svc.RecordPtySession(desktopId, "proc-77", "top", "owner-1", "wsl", "wsl://Ubuntu");
        svc.RecordPtySession(desktopId, "proc-77", "htop", "owner-2", "wsl", "wsl://Ubuntu");

        var attachment = Assert.Single(svc.GetLayout()
            .Desktops.Single(d => d.Id == desktopId).PtySessions!);
        Assert.Equal("htop", attachment.Command);
        Assert.Equal("owner-2", attachment.OwnerProcessId);
    }

    [Fact]
    public void RecordPtySession_KeepsDesktopsIndependent()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("Second");

        svc.RecordPtySession(first, "proc-a", "top", null, "wsl", "wsl://Ubuntu");
        svc.RecordPtySession(second, "proc-b", "htop", null, "ssh", "workspace://host");

        var layout = svc.GetLayout();
        Assert.Equal("proc-a", Assert.Single(layout.Desktops.Single(d => d.Id == first).PtySessions!).SessionId);
        Assert.Equal("proc-b", Assert.Single(layout.Desktops.Single(d => d.Id == second).PtySessions!).SessionId);
    }

    [Fact]
    public void ClosingADesktop_DropsItsPtyRecords()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var doomed = svc.CreateDesktop("Doomed");
        svc.RecordPtySession(doomed, "proc-x", "top", null, "wsl", "wsl://Ubuntu");

        svc.CloseDesktop(doomed);

        var layout = new LayoutService(_store).GetLayout();
        Assert.DoesNotContain(layout.Desktops, d => d.Id == doomed);
        Assert.All(layout.Desktops, d => Assert.Empty(d.PtySessions!));
    }
}
