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
        _store = new SessionStore(TempStore.Migrated(_dbPath));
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

    [Fact]
    public void AddProcess_ReAddNamingANewDaemonProcess_DoesNotKeepTheOldProcessesDaemonInstance()
    {
        // The instance id is the evidence restore uses to tell a restart from an exit. Kept beside
        // a daemon process id it was never recorded for, it names the wrong owner — UpdateProcess
        // already clears it in this case, and a re-add used to disagree.
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("proc-1", d) with { DaemonProcessId = "daemon-old", DaemonInstanceId = "instance-old" });

        // A re-add that carries no linkage at all (a move, a rename) keeps both.
        svc.AddProcess(d, Proc("proc-1", d));
        var kept = svc.GetLayout().Desktops.Single(x => x.Id == d).Processes.Single();
        Assert.Equal("daemon-old", kept.DaemonProcessId);
        Assert.Equal("instance-old", kept.DaemonInstanceId);

        // A re-add with a different daemon process and no instance cannot vouch for the old one.
        svc.AddProcess(d, Proc("proc-1", d) with { DaemonProcessId = "daemon-new" });
        var replaced = svc.GetLayout().Desktops.Single(x => x.Id == d).Processes.Single();
        Assert.Equal("daemon-new", replaced.DaemonProcessId);
        Assert.Null(replaced.DaemonInstanceId);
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

        svc.ShutdownDesktop(second);

        var layout = svc.GetLayout();
        Assert.Single(layout.Desktops);
        Assert.Equal(first, layout.ActiveDesktopId);
    }

    [Fact]
    public void CloseDesktop_LastDesktop_RecreatesDefault()
    {
        var svc = new LayoutService(_store);
        var only = svc.GetLayout().Desktops[0].Id;

        svc.ShutdownDesktop(only);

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

    /// <summary>
    /// AGENTS.md ~354-374: when a process is not moved from another desktop, AddProcess must
    /// scope its persist to the target desktop's row rather than rewriting every desktop — the
    /// same "don't clobber a sibling instance's row" concern the two-instance tests above cover
    /// for other mutations. Observable here as: the other desktop's stored row is untouched
    /// (its updated_at does not move) when nothing about it changed.
    /// </summary>
    [Fact]
    public void AddProcess_WithoutMove_DoesNotRewriteOtherDesktopRow()
    {
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var b = svc.CreateDesktop("B");

        var before = _store.GetAllDesktops().Single(d => d.Id == a).UpdatedAt;
        Thread.Sleep(5);

        svc.AddProcess(b, Proc("p1", b));

        var after = _store.GetAllDesktops().Single(d => d.Id == a).UpdatedAt;
        Assert.Equal(before, after);
    }

    /// <summary>
    /// The move case is the opposite: the source desktop's row set really did change (the
    /// process left it), so that desktop must be covered by the persist too — scoping to only
    /// the destination would leave the source desktop's row unrewritten even though its own
    /// process list changed underneath it.
    /// </summary>
    [Fact]
    public void AddProcess_Move_RewritesSourceDesktopRow()
    {
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var b = svc.CreateDesktop("B");
        svc.AddProcess(a, Proc("p1", a));

        var before = _store.GetAllDesktops().Single(d => d.Id == a).UpdatedAt;
        Thread.Sleep(5);

        svc.AddProcess(b, Proc("p1", b)); // moves p1 from a to b

        var after = _store.GetAllDesktops().Single(d => d.Id == a).UpdatedAt;
        Assert.NotEqual(before, after);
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
    public void SetPlacement_LeavingTheDrawer_DropsTheProcessAtTheEndOfItsDesktop_AndAReloadAgrees()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));
        svc.AddProcess(d, Proc("p3", d));

        svc.SetPlacement("p1", ProcessPlacement.Drawer);
        // Docking does not move it: it keeps its slot while it is on the dock.
        Assert.Equal(new[] { "p1", "p2", "p3" }, svc.GetLayout().Desktops[0].Processes.Select(p => p.Id));

        svc.SetPlacement("p1", ProcessPlacement.Pane);
        Assert.Equal(new[] { "p2", "p3", "p1" }, svc.GetLayout().Desktops[0].Processes.Select(p => p.Id));
        Assert.Equal(ProcessPlacement.Pane, svc.GetLayout().Desktops[0].Processes[2].Placement?.Kind);

        var reloaded = new LayoutService(_store).GetLayout().Desktops.Single(x => x.Id == d);
        Assert.Equal(new[] { "p2", "p3", "p1" }, reloaded.Processes.Select(p => p.Id));
    }

    [Fact]
    public void SetPlacement_PaneOnAProcessThatWasNeverDocked_KeepsItsPlace()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));

        // A restore row or a size change says "pane" about a process that never left the panes.
        svc.SetPlacement("p1", ProcessPlacement.Pane, size: 40);

        Assert.Equal(new[] { "p1", "p2" }, svc.GetLayout().Desktops[0].Processes.Select(p => p.Id));
    }

    /// <summary>Every process's place as a fresh service reads it back: <c>desktop:process=kind</c>, in list order.</summary>
    private string PlacesOnDisk() => string.Join(" ", new LayoutService(_store).GetLayout().Desktops
        .SelectMany(d => d.Processes.Select(p => $"{d.Name}:{p.Id}={p.Placement?.Kind ?? ProcessPlacement.Pane}")));

    [Fact]
    public void SetPlacement_ChangesOnlyTheProcessItNames_HoweverManyAreDocked()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.RenameDesktop(d, "one");
        var e = svc.CreateDesktop("two");
        foreach (var id in new[] { "p1", "p2", "p3", "p4" }) svc.AddProcess(d, Proc(id, d));
        svc.AddProcess(e, Proc("q1", e));
        svc.SetForeground(d, "p4");

        foreach (var id in new[] { "p1", "p2", "p3" }) svc.SetPlacement(id, ProcessPlacement.Drawer);
        Assert.Equal("one:p1=drawer one:p2=drawer one:p3=drawer one:p4=pane two:q1=pane", PlacesOnDisk());

        svc.SetPlacement("p2", ProcessPlacement.Pane);
        Assert.Equal("one:p1=drawer one:p3=drawer one:p4=pane one:p2=pane two:q1=pane", PlacesOnDisk());

        // Said twice, or about a process that is not there: nothing moves.
        svc.SetPlacement("p1", ProcessPlacement.Drawer);
        Assert.Null(svc.SetPlacement("nope", ProcessPlacement.Pane));
        Assert.Equal("one:p1=drawer one:p3=drawer one:p4=pane one:p2=pane two:q1=pane", PlacesOnDisk());
        // Where a process sits says nothing about which one is in front; the window decides that.
        Assert.Equal("p4", new LayoutService(_store).GetLayout().Desktops.Single(x => x.Id == d).ForegroundProcessId);
    }

    [Fact]
    public void Placement_SurvivesADetachAndReattach_ARename_AndAStateChange()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.RenameDesktop(d, "one");
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));
        svc.SetPlacement("p1", ProcessPlacement.Drawer);

        svc.DetachDesktop(d, "stand-in", "stand-in");
        Assert.Equal("one:p1=drawer one:p2=pane", PlacesOnDisk());
        svc.ReattachDesktop(d);
        svc.AddProcess(d, Proc("p1", d) with { Name = "renamed" }); // how the window re-sends a process
        svc.UpdateProcess("p1", state: "exited");

        var p1 = new LayoutService(_store).GetLayout().Desktops.Single(x => x.Id == d).Processes.Single(p => p.Id == "p1");
        Assert.Equal(ProcessPlacement.Drawer, p1.Placement?.Kind);
        Assert.Equal("exited", p1.State);
    }

    [Theory]
    [InlineData(false)] // the window re-adds it on the other desktop
    [InlineData(true)]  // `beaglectl desktop move`
    public void ADockedProcess_MovedToAnotherDesktop_IsDockedThere_AndTheOthersStay(bool byMove)
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.RenameDesktop(d, "one");
        var e = svc.CreateDesktop("two");
        // The desktop's console (its CLI) is never moved (docs/features/cli.md): it comes first, and p1 is a second shell.
        foreach (var id in new[] { "cli", "p1", "p2", "p3" }) svc.AddProcess(d, Proc(id, d));
        svc.AddProcess(e, Proc("q1", e));
        svc.SetPlacement("p1", ProcessPlacement.Drawer);
        svc.SetPlacement("p2", ProcessPlacement.Drawer);

        if (byMove) svc.MoveProcess("p1", e);
        else svc.AddProcess(e, Proc("p1", e));

        Assert.Equal("one:cli=pane one:p2=drawer one:p3=pane two:q1=pane two:p1=drawer", PlacesOnDisk());
    }

    [Fact]
    public void RemovingADockedProcess_LeavesTheOtherCards()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.RenameDesktop(d, "one");
        foreach (var id in new[] { "p1", "p2", "p3" }) svc.AddProcess(d, Proc(id, d));
        foreach (var id in new[] { "p1", "p2" }) svc.SetPlacement(id, ProcessPlacement.Drawer);

        svc.RemoveProcess("p1");

        Assert.Equal("one:p2=drawer one:p3=pane", PlacesOnDisk());
    }

    [Fact]
    public void DockColumns_DefaultToOnePreviewColumn_SoAnOlderLayoutsDockedProcessesStayInIt()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.SetPlacement("p1", ProcessPlacement.Drawer);

        var desktop = svc.GetLayout().Desktops[0];
        Assert.Equal(DockColumns.Default, desktop.DockColumns);
        Assert.Null(desktop.Processes[0].Placement?.Column);
        Assert.Equal(DockColumns.DefaultColumnId, DockColumns.ColumnOf(desktop.DockColumns, desktop.Processes[0].Placement?.Column).Id);
    }

    [Fact]
    public void SetDockColumns_And_PlacementColumn_SurviveAReload_AndARemovedColumnsProcessMovesToTheFirst()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));
        Assert.True(svc.SetDockColumns(d, [new("main", DockColumns.Preview), new("icons", DockColumns.Compact)]));
        svc.SetPlacement("p1", ProcessPlacement.Drawer, column: "icons");
        svc.SetPlacement("p2", ProcessPlacement.Drawer);

        var reloaded = new LayoutService(_store).GetLayout().Desktops.Single(x => x.Id == d);
        Assert.Equal(new[] { "main", "icons" }, reloaded.DockColumns!.Select(c => c.Id));
        Assert.Equal(DockColumns.Compact, reloaded.DockColumns![1].Type);
        Assert.Equal("icons", reloaded.Processes.Single(p => p.Id == "p1").Placement?.Column);
        Assert.Equal(ProcessPlacement.Drawer, reloaded.Processes.Single(p => p.Id == "p1").Placement?.Kind);

        // Undocking keeps the column, so docking it again puts it back where it was.
        svc.SetPlacement("p1", ProcessPlacement.Pane);
        Assert.Equal("icons", svc.GetLayout().Desktops[0].Processes.Single(p => p.Id == "p1").Placement?.Column);

        Assert.True(svc.SetDockColumns(d, [new("main", DockColumns.Preview)]));
        Assert.Null(new LayoutService(_store).GetLayout().Desktops.Single(x => x.Id == d)
            .Processes.Single(p => p.Id == "p1").Placement?.Column);
        Assert.False(svc.SetDockColumns("nope", DockColumns.Default));
    }

    [Fact]
    public void DockColumns_Find_TakesAnIdAPositionOrAType()
    {
        IReadOnlyList<DockColumn> cols = [new("main", DockColumns.Preview), new("c-1", DockColumns.Compact)];
        Assert.Equal("c-1", DockColumns.Find(cols, "c-1")?.Id);
        Assert.Equal("c-1", DockColumns.Find(cols, "2")?.Id);
        Assert.Equal("c-1", DockColumns.Find(cols, "compact")?.Id);
        Assert.Equal("main", DockColumns.Find(null, "preview")?.Id);
        Assert.Null(DockColumns.Find(cols, "3"));
        Assert.Null(DockColumns.Find(cols, "nope"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(DockColumns.MaxColumns + 1)]
    public void DockColumns_Validate_RefusesNoColumnsAndTooMany(int count)
    {
        var columns = Enumerable.Range(0, count).Select(i => new DockColumn($"c{i}", DockColumns.Preview)).ToList();
        Assert.NotNull(DockColumns.Validate(columns));
    }

    [Fact]
    public void DockColumns_Validate_RefusesBadIdsTypesAndDuplicates()
    {
        Assert.Null(DockColumns.Validate([new("a", "preview"), new("b-2_x", "compact")]));
        Assert.NotNull(DockColumns.Validate([new("a", "preview"), new("a", "compact")]));
        Assert.NotNull(DockColumns.Validate([new("a", "huge")]));
        Assert.NotNull(DockColumns.Validate([new("../x", "preview")]));
        Assert.NotNull(DockColumns.Validate([new(new string('a', DockColumns.MaxIdChars + 1), "preview")]));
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

    // -- Shared store: two services over one database --------------------------

    /// <summary>
    /// The documented default is one <c>sessions.db</c> shared by the dev backend and an installed
    /// app. Persist used to be a full rewrite that deleted every desktop absent from the writer's
    /// in-memory list, so any mutation in one process erased the other's desktops (and, by
    /// cascade, their attachments).
    /// </summary>
    [Fact]
    public void TwoServices_OneStore_AMutationInOneDoesNotDeleteTheOthersDesktop()
    {
        var a = new LayoutService(_store);
        var b = new LayoutService(_store);

        var bDesktop = b.GetLayout().Desktops[0].Id;
        b.AddProcess(bDesktop, Proc("b-proc", bDesktop));

        var aDesktop = a.CreateDesktop("A's desktop");

        // B mutates something that is only its own.
        b.UpdateProcess("b-proc", state: "exited");

        var rows = _store.GetAllDesktops();
        Assert.Contains(rows, d => d.Id == aDesktop);
        Assert.Contains(rows, d => d.Id == bDesktop);
        Assert.Equal("exited", _store.GetProcessesForDesktop(bDesktop).Single().State);
    }

    [Fact]
    public void TwoServices_OneStore_EachSeesTheOthersDesktopOnItsNextMutation()
    {
        var a = new LayoutService(_store);
        var b = new LayoutService(_store);
        var aDesktop = a.CreateDesktop("A");

        // B has never loaded A's desktop, yet a mutation aimed at it must land: mutations reload.
        b.AddProcess(aDesktop, Proc("p-on-a", aDesktop));

        Assert.Single(_store.GetProcessesForDesktop(aDesktop));
        Assert.Single(a.GetLayout().Desktops.Single(d => d.Id == aDesktop).Processes);
    }

    /// <summary>
    /// The active desktop is per process. Two GUIs over one database each show their own tab;
    /// Load used to reset <c>_activeDesktopId</c> from the store and Persist wrote <c>is_active</c>
    /// for every row, so any mutation in one process flipped the other's active tab and they
    /// ping-ponged. A fresh process still adopts the stored value — that is what the column is for.
    /// </summary>
    [Fact]
    public void TwoServices_OneStore_EachKeepsItsOwnActiveDesktopWhenTheOtherPersists()
    {
        var a = new LayoutService(_store);
        var first = a.GetLayout().Desktops[0].Id;
        var second = a.CreateDesktop("Second");          // a: second; store: second

        var b = new LayoutService(_store);
        // A fresh instance adopts the stored active desktop on its first load.
        Assert.Equal(second, b.GetLayout().ActiveDesktopId);

        b.SetActiveDesktop(first);                       // b: first; store: first
        Assert.Equal(first, b.GetLayout().ActiveDesktopId);
        // a did not change its mind, so b's persist must not have changed a's tab.
        Assert.Equal(second, a.GetLayout().ActiveDesktopId);

        // a persists something unrelated to the active marker...
        a.RenameDesktop(second, "renamed by a");
        // ...and keeps its own active desktop, without moving b's or the store's.
        Assert.Equal(second, a.GetLayout().ActiveDesktopId);
        Assert.Equal(first, b.GetLayout().ActiveDesktopId);
        Assert.Equal(first, _store.GetAllDesktops().Single(d => d.IsActive).Id);

        // A third process adopts the last one that actually CHANGED its active desktop (b), not
        // the last one that happened to persist (a).
        Assert.Equal(first, new LayoutService(_store).GetLayout().ActiveDesktopId);
    }

    [Fact]
    public void ActiveDesktop_FallsBackToTheStoredOne_WhenTheRememberedOneWasDetachedElsewhere()
    {
        var a = new LayoutService(_store);
        var first = a.GetLayout().Desktops[0].Id;
        var second = a.CreateDesktop("Second");
        Assert.Equal(second, a.GetLayout().ActiveDesktopId);

        // Another process detaches a's active desktop; its own active marker moves to `first`.
        var b = new LayoutService(_store);
        b.DetachDesktop(second);

        // a cannot keep showing a detached desktop as active, so it adopts what the store says.
        Assert.Equal(first, a.GetLayout().ActiveDesktopId);
    }

    /// <summary>
    /// AGENTS.md ~634-653: <c>EnsureAtLeastOneAttachedDesktop</c> reassigning
    /// <c>_activeDesktopId</c> when the current value is not attached must persist that
    /// reassignment itself, rather than relying on a caller to persist afterwards — a caller
    /// like <c>GetLayout()</c> never does. Every normal mutation path already funnels through
    /// <c>Load()</c>'s own active-desktop resolution first, which never leaves this method needing
    /// to reassign; reflection forces the otherwise-unreachable precondition (an in-memory active
    /// id that names no attached desktop) so this method's own persist responsibility is verified
    /// in isolation, independent of whether any current caller can reach it.
    /// </summary>
    [Fact]
    public void EnsureAtLeastOneAttachedDesktop_PersistsAReassignedActiveId()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("Second"); // active = second, persisted
        Assert.Equal(second, _store.GetAllDesktops().Single(d => d.IsActive).Id);

        var activeField = typeof(LayoutService).GetField("_activeDesktopId",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        activeField.SetValue(svc, "not-a-real-desktop");

        var ensureMethod = typeof(LayoutService).GetMethod("EnsureAtLeastOneAttachedDesktop",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ensureMethod.Invoke(svc, null);

        // The reassignment must have landed in the store immediately, not only in memory.
        var storedActive = _store.GetAllDesktops().Single(d => d.IsActive).Id;
        Assert.True(storedActive is not "not-a-real-desktop");
        Assert.True(storedActive == first || storedActive == second);
    }

    [Fact]
    public void TwoServices_OneStore_AnExplicitShutdownStillDeletes()
    {
        var a = new LayoutService(_store);
        var b = new LayoutService(_store);
        var first = a.GetLayout().Desktops[0].Id;
        var doomed = a.CreateDesktop("Doomed");

        b.ShutdownDesktop(doomed);

        var rows = _store.GetAllDesktops();
        Assert.DoesNotContain(rows, d => d.Id == doomed);
        Assert.Contains(rows, d => d.Id == first);
    }

    [Fact]
    public void RemoveProcess_DeletesTheRowFromTheStore()
    {
        var svc = new LayoutService(_store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Proc("p1", d));
        svc.AddProcess(d, Proc("p2", d));

        svc.RemoveProcess("p1");

        Assert.Equal(new[] { "p2" }, _store.GetProcessesForDesktop(d).Select(p => p.Id));
    }

    // -- Detached desktops are never active -----------------------------------

    [Fact]
    public void SetActiveDesktop_RefusesADetachedDesktop()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("B");
        svc.DetachDesktop(second);
        Assert.Equal(first, svc.GetLayout().ActiveDesktopId);

        svc.SetActiveDesktop(second);

        Assert.Equal(first, svc.GetLayout().ActiveDesktopId);
    }

    [Fact]
    public void CreateDesktop_DuplicateIdOfADetachedDesktop_DoesNotActivateIt()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("B");
        svc.DetachDesktop(second);

        var returned = svc.CreateDesktop("B again", second);

        var layout = svc.GetLayout();
        Assert.Equal(second, returned);
        Assert.Equal(first, layout.ActiveDesktopId);
        Assert.NotNull(layout.Desktops.Single(d => d.Id == second).DetachedAt);
        Assert.Equal(2, layout.Desktops.Count);
    }

    [Fact]
    public void ReorderDesktop_IndexesTheAttachedListLikeTheGuiDoes()
    {
        // Full order: [a, detached, b, c]. The GUI shows [a, b, c] and drags within that list, so
        // moving tab 0 to tab 2 must yield tabs [b, c, a] — and leave the detached one in place.
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var detached = svc.CreateDesktop("Detached");
        var b = svc.CreateDesktop("B");
        var c = svc.CreateDesktop("C");
        svc.DetachDesktop(detached);

        svc.ReorderDesktop(0, 2);

        var all = svc.GetLayout().Desktops;
        Assert.Equal(new[] { b, detached, c, a }, all.Select(d => d.Id));
        Assert.Equal(new[] { b, c, a }, all.Where(d => d.DetachedAt is null).Select(d => d.Id));
    }

    [Fact]
    public void ReorderDesktop_OutOfRangeForTheAttachedList_IsANoOp()
    {
        var svc = new LayoutService(_store);
        var a = svc.GetLayout().Desktops[0].Id;
        var detached = svc.CreateDesktop("Detached");
        var b = svc.CreateDesktop("B");
        svc.DetachDesktop(detached);

        // Index 2 exists in the full list (3 rows) but not among the 2 tabs.
        svc.ReorderDesktop(0, 2);

        Assert.Equal(new[] { a, detached, b }, svc.GetLayout().Desktops.Select(d => d.Id));
    }
}
