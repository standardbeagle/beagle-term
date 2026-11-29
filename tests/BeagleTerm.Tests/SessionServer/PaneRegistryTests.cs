using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Panes;

/// <summary>
/// The fake tmux's pane numbers: <c>%N</c> per terminal, <c>@N</c> per window, a split joining the
/// window it split, and a respawned pane keeping its number while the old process's exit leaves it be.
/// </summary>
public class PaneRegistryTests
{
    private static (PaneRegistry Registry, int Leader, int Mate) Window()
    {
        var r = new PaneRegistry();
        var leader = r.Allocate();
        r.Bind("lead", leader, window: leader, cwd: "/home/u");
        var mate = r.Allocate();
        r.Bind("mate", mate, window: leader, title: "researcher");
        return (r, leader, mate);
    }

    [Fact]
    public void Numbers_AreDaemonWide_AndNeverReused()
    {
        var r = new PaneRegistry();
        var a = r.Allocate();
        r.Bind("a", a, a);
        r.Forget("a");
        var b = r.Allocate();
        Assert.True(b > a);
        Assert.Null(r.ResolveProcess(PaneRegistry.PaneId(a)));
    }

    [Fact]
    public void Ids_TakeTmuxsShape()
    {
        Assert.Equal("%3", PaneRegistry.PaneId(3));
        Assert.Equal("@3", PaneRegistry.WindowId(3));
    }

    [Fact]
    public void ResolveProcess_TakesPaneIds_WindowIds_AndProcessIds()
    {
        var (r, leader, mate) = Window();
        Assert.Equal("lead", r.ResolveProcess(PaneRegistry.PaneId(leader)));
        Assert.Equal("mate", r.ResolveProcess(PaneRegistry.PaneId(mate)));
        Assert.Equal("lead", r.ResolveProcess(PaneRegistry.WindowId(leader)));
        Assert.Equal("mate", r.ResolveProcess("mate"));
        Assert.Null(r.ResolveProcess("%999"));
        Assert.Null(r.ResolveProcess("@999"));
        Assert.Null(r.ResolveProcess("nobody"));
        Assert.Null(r.ResolveProcess("%x"));
        Assert.Null(r.ResolveProcess(""));
        Assert.Null(r.ResolveProcess(null));
    }

    [Fact]
    public void ResolveWindow_FindsTheWindowOfAnyPane()
    {
        var (r, leader, mate) = Window();
        Assert.Equal(leader, r.ResolveWindow(PaneRegistry.PaneId(mate)));
        Assert.Equal(leader, r.ResolveWindow(PaneRegistry.WindowId(leader)));
        Assert.Equal(leader, r.ResolveWindow("mate"));
        Assert.Null(r.ResolveWindow(PaneRegistry.WindowId(mate))); // a split opens no window of its own
        Assert.Null(r.ResolveWindow("%999"));
        Assert.Null(r.ResolveWindow(null));
    }

    [Fact]
    public void AWindowOutlivesItsLeader_WhileATeammateIsInIt()
    {
        var (r, leader, mate) = Window();
        r.Forget("lead");
        Assert.Equal(leader, r.ResolveWindow(PaneRegistry.WindowId(leader)));
        Assert.Equal("mate", r.ResolveProcess(PaneRegistry.WindowId(leader)));
        Assert.Null(r.RootOf(leader));
        r.Forget("mate");
        Assert.Null(r.ResolveWindow(PaneRegistry.WindowId(leader)));
    }

    [Fact]
    public void InWindow_PutsTheLeaderFirst_ThenByNumber()
    {
        var r = new PaneRegistry();
        var leader = r.Allocate();
        var b = r.Allocate();
        var c = r.Allocate();
        // Bound out of order: the leader last.
        r.Bind("c", c, leader);
        r.Bind("b", b, leader);
        r.Bind("lead", leader, leader);
        var other = r.Allocate();
        r.Bind("other", other, other);

        Assert.Equal(["lead", "b", "c"], r.InWindow(leader).Select(p => p.ProcessId));
        Assert.Equal(["other"], r.InWindow(other).Select(p => p.ProcessId));
        Assert.Equal("lead", r.RootOf(leader));
    }

    [Fact]
    public void Rebind_MovesThePane_AndTheOldProcesssExitLeavesItAlone()
    {
        var (r, _, mate) = Window();
        r.Rebind("mate", "mate2");

        Assert.False(r.TryGet("mate", out _));
        Assert.True(r.TryGet("mate2", out var pane));
        Assert.Equal(mate, pane.Number);
        Assert.Equal("researcher", pane.Title);
        Assert.Equal("mate2", r.ResolveProcess(PaneRegistry.PaneId(mate)));

        r.Forget("mate"); // the replaced process exits afterwards
        Assert.Equal("mate2", r.ResolveProcess(PaneRegistry.PaneId(mate)));
    }

    [Fact]
    public void Rebind_OfAnUnknownProcess_DoesNothing()
    {
        var (r, _, _) = Window();
        r.Rebind("nobody", "x");
        Assert.False(r.TryGet("x", out _));
    }

    [Fact]
    public void TitleAndCwd_AreKeptPerPane()
    {
        var (r, _, _) = Window();
        r.SetTitle("lead", "team-lead");
        r.SetCwd("mate", "/repo");
        r.SetTitle("nobody", "x");
        Assert.True(r.TryGet("lead", out var lead));
        Assert.Equal("team-lead", lead.Title);
        Assert.Equal("/home/u", lead.Cwd);
        Assert.True(r.TryGet("mate", out var mate));
        Assert.Equal("/repo", mate.Cwd);
        Assert.False(r.TryGet("nobody", out _));
    }

    /// <summary>
    /// Window numbers are never reused, and a window's name, desktop, opener, active pane and
    /// session current were never removed: a daemon kept every window it ever made in five maps.
    /// An empty window's metadata goes now — except the opener link while a live window was opened
    /// from it, which is how that window still finds its session.
    /// </summary>
    [Fact]
    public void AnEmptyWindow_LeavesNoMetadata_ButKeepsTheSessionChainForLiveWindows()
    {
        var r = new PaneRegistry();
        var root = r.Allocate();
        r.Bind("lead", root, root);
        var w2 = r.Allocate();
        r.Bind("two", w2, w2);
        r.SetOpener(w2, root);
        r.SetWindowName(w2, "team");
        r.SetWindowDesktop(w2, "desk-1");
        r.SetActive(w2, "two");
        r.SetCurrent(w2);
        var w3 = r.Allocate();
        r.Bind("three", w3, w3);
        r.SetOpener(w3, w2);
        r.SetWindowName(w3, "inner");

        // w2 empties while w3, opened from it, lives: w3 is still in lead's session.
        r.Forget("two");
        Assert.Null(r.WindowName(w2));
        Assert.Null(r.WindowDesktop(w2));
        Assert.True(r.SameSession("lead", "three"));

        r.Forget("three");
        r.Forget("lead");
        Assert.Equal(0, r.WindowMetadataCount);
    }

    [Fact]
    public void AWindowEmptiedByAMove_IsPruned_AndItsDestinationKept()
    {
        var r = new PaneRegistry();
        var a = r.Allocate();
        r.Bind("a", a, a);
        var b = r.Allocate();
        r.Bind("b", b, b);
        r.SetWindowName(b, "doomed");
        r.SetWindowName(a, "kept");

        Assert.True(r.Move("b", a)); // join-pane: b's window is empty now

        Assert.Null(r.WindowName(b));
        Assert.Equal("kept", r.WindowName(a));
    }
}
