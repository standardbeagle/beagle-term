using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// Detach, reattach, shut down.
///
/// <para>
/// Closing a tab used to DELETE the desktop, which left its sessions running in the daemon with
/// nothing pointing at them — work you could neither see nor stop. Closing now detaches: the
/// desktop keeps everything and stops being a tab, so it can be brought back. Ending its work is
/// shutdown, which is separate and deliberate.
/// </para>
/// </summary>
public sealed class DesktopLifecycleTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"beagle-life-{Guid.NewGuid():N}.db");
    private readonly SessionStore _store;

    public DesktopLifecycleTests() => _store = new SessionStore(TempStore.Migrated(_dbPath));

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static DesktopSnapshot? Find(LayoutSnapshot layout, string id)
        => layout.Desktops.FirstOrDefault(d => d.Id == id);

    private static IEnumerable<DesktopSnapshot> Attached(LayoutSnapshot layout)
        => layout.Desktops.Where(d => d.DetachedAt is null);

    [Fact]
    public void Detach_KeepsTheDesktopAndEverythingOnIt()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("Second");
        svc.AddProcess(second, new DesktopProcess
        {
            Id = "proc-1", DesktopId = second, Name = "PowerShell", Type = "powershell",
        });
        svc.RecordAttachment(second, "pty-1", DesktopAttachmentKinds.Pty, command: "top");

        svc.DetachDesktop(second);

        // Survives a GUI restart with its contents intact — that is what makes it reattachable.
        var reloaded = Find(new LayoutService(_store).GetLayout(), second);
        Assert.NotNull(reloaded);
        Assert.NotNull(reloaded!.DetachedAt);
        Assert.Equal("proc-1", Assert.Single(reloaded.Processes).Id);
        Assert.Equal("pty-1", Assert.Single(reloaded.Attachments!).Id);
        Assert.Equal(first, new LayoutService(_store).GetLayout().ActiveDesktopId);
    }

    [Fact]
    public void Reattach_BringsItBackAsATabAndMakesItActive()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");
        svc.RecordAttachment(second, "pty-1", DesktopAttachmentKinds.Pty, command: "top");
        svc.DetachDesktop(second);

        // A different instance reattaches it — the common case after a restart.
        var other = new LayoutService(_store);
        Assert.True(other.ReattachDesktop(second));

        var layout = new LayoutService(_store).GetLayout();
        Assert.Null(Find(layout, second)!.DetachedAt);
        Assert.Equal(second, layout.ActiveDesktopId);
        Assert.Equal("pty-1", Assert.Single(Find(layout, second)!.Attachments!).Id);
    }

    [Fact]
    public void Shutdown_RemovesTheDesktopAndItsRecords()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var doomed = svc.CreateDesktop("Doomed");
        svc.RecordAttachment(doomed, "pty-1", DesktopAttachmentKinds.Pty, command: "top");

        svc.ShutdownDesktop(doomed);

        Assert.Null(Find(new LayoutService(_store).GetLayout(), doomed));
    }

    /// <summary>
    /// A detached desktop is not a tab, so it cannot be the one the GUI is showing. Making it
    /// active would leave the window rendering nothing.
    /// </summary>
    [Fact]
    public void ActiveNeverLandsOnADetachedDesktop()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("Second");
        svc.SetActiveDesktop(second);

        svc.DetachDesktop(second);

        var layout = svc.GetLayout();
        Assert.Equal(first, layout.ActiveDesktopId);
        Assert.NotNull(Find(layout, second)!.DetachedAt);
    }

    /// <summary>
    /// The GUI must always have something to render. The guarantee is on ATTACHED desktops, not on
    /// rows — detaching the last tab leaves rows behind by design, and a row-count test would hand
    /// the user an empty window with their desktops sitting invisibly in the database.
    /// </summary>
    [Fact]
    public void DetachingTheLastTab_ProducesAFreshOne_WithoutLosingTheDetachedOne()
    {
        var svc = new LayoutService(_store);
        var only = svc.GetLayout().Desktops[0].Id;

        svc.DetachDesktop(only);

        var layout = svc.GetLayout();
        var attached = Attached(layout).ToList();
        Assert.Single(attached);
        Assert.NotEqual(only, attached[0].Id);
        Assert.Equal(attached[0].Id, layout.ActiveDesktopId);

        // The detached one is still there to reconnect to.
        Assert.NotNull(Find(layout, only)!.DetachedAt);
    }

    /// <summary>
    /// The GUI does not consume the layout broadcast, so when it closes its last tab it renders the
    /// stand-in itself and names it. The backend's replacement must BE that desktop, not a second
    /// one with an id the GUI has never heard of.
    /// </summary>
    [Fact]
    public void DetachingTheLastTab_AdoptsTheReplacementTheGuiNamed()
    {
        var svc = new LayoutService(_store);
        var only = svc.GetLayout().Desktops[0].Id;

        svc.DetachDesktop(only, "gui-minted-id", "Desktop 2");

        var layout = svc.GetLayout();
        var attached = Assert.Single(Attached(layout));
        Assert.Equal("gui-minted-id", attached.Id);
        Assert.Equal("Desktop 2", attached.Name);
        Assert.Equal("gui-minted-id", layout.ActiveDesktopId);
        Assert.NotNull(Find(layout, only)!.DetachedAt);
    }

    /// <summary>
    /// A daemon's store holds one host's desktops, and the window shows every host's: it must not
    /// make a desktop of its own when its last one is closed or shut down — the window may well have
    /// tabs from other hosts, and a fresh "Desktop N" kept coming back on the host the user had just
    /// emptied. A replacement the window names is still made, because the window asked for it.
    /// </summary>
    [Fact]
    public void AHostsStore_ClosingOrShuttingDownItsLastDesktop_MakesNoneOfItsOwn()
    {
        var svc = new LayoutService(_store, keepsAWindowTab: false);
        var closed = svc.CreateDesktop("demo");
        var shut = svc.CreateDesktop("Desktop X");

        svc.DetachDesktop(closed);
        svc.ShutdownDesktop(shut);

        var layout = svc.ListDesktops();
        Assert.Empty(Attached(layout));
        Assert.Equal(closed, Assert.Single(layout.Desktops).Id);
    }

    [Fact]
    public void AHostsStore_StillMakesTheReplacementTheWindowNamed()
    {
        var svc = new LayoutService(_store, keepsAWindowTab: false);
        var only = svc.CreateDesktop("only");

        svc.DetachDesktop(only, "gui-minted-id", "Desktop 2");

        var attached = Assert.Single(Attached(svc.ListDesktops()));
        Assert.Equal("gui-minted-id", attached.Id);
    }

    [Fact]
    public void DetachingAnOrdinaryTab_IgnoresAReplacementId()
    {
        var svc = new LayoutService(_store);
        var first = svc.GetLayout().Desktops[0].Id;
        var second = svc.CreateDesktop("Second");

        svc.DetachDesktop(second, "unwanted", "Unwanted");

        var layout = svc.GetLayout();
        Assert.Null(Find(layout, "unwanted"));
        Assert.Equal(first, Assert.Single(Attached(layout)).Id);
    }

    [Fact]
    public void ShuttingDownTheLastTab_AlsoProducesAFreshOne()
    {
        var svc = new LayoutService(_store);
        var only = svc.GetLayout().Desktops[0].Id;

        svc.ShutdownDesktop(only);

        var layout = svc.GetLayout();
        Assert.Single(Attached(layout));
        Assert.Null(Find(layout, only));
    }

    [Fact]
    public void DetachIsIdempotent_AndKeepsTheOriginalDetachTime()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");

        svc.DetachDesktop(second);
        var first = Find(svc.GetLayout(), second)!.DetachedAt;
        svc.DetachDesktop(second);

        Assert.Equal(first, Find(svc.GetLayout(), second)!.DetachedAt);
    }

    /// <summary>
    /// A reattach that did not happen must say so: the handler answers <c>desktop:reattached</c>
    /// only on a real detached → attached transition, because the frontend rebuilds the tab from
    /// that reply. <see cref="LayoutService.IsKnownDesktop"/> tells the two false cases apart.
    /// </summary>
    [Fact]
    public void ReattachingSomethingThatWasNeverDetached_DoesNothing_AndReportsIt()
    {
        var svc = new LayoutService(_store);
        var only = svc.GetLayout().Desktops[0].Id;

        Assert.False(svc.ReattachDesktop(only));
        Assert.False(svc.ReattachDesktop("no-such-desktop"));

        Assert.True(svc.IsKnownDesktop(only));
        Assert.False(svc.IsKnownDesktop("no-such-desktop"));
        Assert.Single(Attached(svc.GetLayout()));
    }

    /// <summary>
    /// Detached desktops still hold their sort order, so reattaching does not shuffle the strip.
    /// </summary>
    [Fact]
    public void DetachedDesktopsAreStillReturned_SoTheGuiCanListThem()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var a = svc.CreateDesktop("A");
        var b = svc.CreateDesktop("B");
        svc.DetachDesktop(a);
        svc.DetachDesktop(b);

        var layout = new LayoutService(_store).GetLayout();
        Assert.Equal(2, layout.Desktops.Count(d => d.DetachedAt is not null));
        Assert.Contains(layout.Desktops, d => d.Id == a);
        Assert.Contains(layout.Desktops, d => d.Id == b);
    }

    // -- The close summary (B6a) ---------------------------------------------

    private static DesktopCloseSummary Summary(int liveAgents, int blockedAgents = 0) => new(
        new Dictionary<string, int> { ["agent"] = liveAgents, ["terminal"] = 2 },
        blockedAgents > 0 ? new Dictionary<string, int> { ["agent"] = blockedAgents } : new Dictionary<string, int>());

    /// <summary>
    /// A detached desktop's children are not in the page's memory, so what was going on in it when
    /// it closed has to be stored: "closed 2h ago · 1 agent was working" reads it back.
    /// </summary>
    [Fact]
    public void Detach_KeepsTheCloseSummary_AcrossARestart()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");

        svc.DetachDesktop(second, closeSummary: Summary(liveAgents: 1, blockedAgents: 1));

        var summary = Find(new LayoutService(_store).GetLayout(), second)!.CloseSummary;
        Assert.NotNull(summary);
        Assert.Equal(1, summary!.Live["agent"]);
        Assert.Equal(2, summary.Live["terminal"]);
        Assert.Equal(1, summary.Blocked["agent"]);
    }

    /// <summary>
    /// Every mutation re-reads and rewrites the desktop rows. A rename of ANOTHER desktop, or of
    /// this one, must carry the summary through rather than writing it back as null.
    /// </summary>
    [Fact]
    public void LaterMutations_DoNotEraseTheSummary()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");
        svc.DetachDesktop(second, closeSummary: Summary(liveAgents: 1));

        var other = new LayoutService(_store);
        other.CreateDesktop("Third");
        other.RenameDesktop(second, "Renamed");
        other.ReorderDesktop(0, 1);

        Assert.Equal(1, Find(new LayoutService(_store).GetLayout(), second)!.CloseSummary!.Live["agent"]);
    }

    [Fact]
    public void Reattach_ClearsTheSummary_BecauseItDescribedTheDesktopWhileItWasAway()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");
        svc.DetachDesktop(second, closeSummary: Summary(liveAgents: 1));

        Assert.True(svc.ReattachDesktop(second));

        Assert.Null(Find(new LayoutService(_store).GetLayout(), second)!.CloseSummary);
    }

    /// <summary>
    /// A second close of a desktop that is already away saw nothing of it; like the detach time,
    /// the summary of the first close stands.
    /// </summary>
    [Fact]
    public void ARepeatDetach_KeepsTheFirstSummary()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");
        svc.DetachDesktop(second, closeSummary: Summary(liveAgents: 3));

        svc.DetachDesktop(second, closeSummary: Summary(liveAgents: 0));

        Assert.Equal(3, Find(svc.GetLayout(), second)!.CloseSummary!.Live["agent"]);
    }

    [Fact]
    public void ADetachWithoutASummary_ReadsAsNone()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");

        svc.DetachDesktop(second);

        Assert.Null(Find(new LayoutService(_store).GetLayout(), second)!.CloseSummary);
    }
}
