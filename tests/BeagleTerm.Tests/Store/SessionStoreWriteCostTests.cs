using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// What the store does per write and per layout reload. Numbers live in
/// <c>Perf/StoreWriteCostProbe</c>; these pin the mechanisms.
/// </summary>
public sealed class SessionStoreWriteCostTests
{
    /// <summary>
    /// WAL with <c>synchronous = NORMAL</c>: commits are not fsynced one by one (FULL, the
    /// default, cost 7.7 ms per history insert). Still corruption-safe under WAL; only the newest
    /// commits can be lost, and only to an OS crash or power loss.
    /// </summary>
    [Fact]
    public void Store_UsesWalWithNormalSynchronous()
    {
        using var store = TempStore.Create();

        Assert.Equal(1L, store.SynchronousLevel);
    }

    /// <summary>
    /// The one-snapshot layout read returns exactly what the per-desktop queries return — rows
    /// grouped to the right desktop, each desktop's processes and attachments in their own order —
    /// with sort orders and creation times deliberately interleaved ACROSS desktops, so a grouping
    /// that leaked the global order would show.
    /// </summary>
    [Fact]
    public void ReadLayoutRows_MatchesThePerDesktopQueries()
    {
        using var store = TempStore.Create();
        var t0 = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        string[] ids = ["d-b", "d-a", "d-c"];
        for (var d = 0; d < ids.Length; d++)
        {
            store.UpsertDesktop(new Desktop
            {
                Id = ids[d], Name = $"Desktop {d}", SortOrder = d, CreatedAt = t0, UpdatedAt = t0,
            });
            if (d != 2) store.SetDesktopLayoutJson(ids[d], $$"""{"focus":"{{ids[d]}}"}""");
        }

        for (var i = 0; i < 12; i++)
        {
            var desktop = ids[i % 2];
            store.UpsertDesktopProcess(new DesktopProcess
            {
                Id = $"p{i}", DesktopId = desktop, Name = $"n{11 - i}", Type = "powershell",
                SortOrder = (i * 7) % 5, CreatedAt = t0,
            });
            store.UpsertDesktopAttachment(new DesktopAttachment
            {
                AttachmentId = $"a{i}", DesktopId = ids[(i + 1) % 3], Kind = DesktopAttachmentKinds.Pty,
                CreatedAt = t0.AddMinutes((i * 5) % 7),
            });
        }

        var rows = store.ReadLayoutRows();

        Assert.Equal(store.GetAllDesktops().Select(d => d.Id), rows.Desktops.Select(r => r.Desktop.Id));
        foreach (var (desktop, layoutJson) in rows.Desktops)
        {
            Assert.Equal(store.GetDesktopLayoutJson(desktop.Id), layoutJson);
            Assert.Equal(store.GetProcessesForDesktop(desktop.Id).Select(p => p.Id),
                rows.Processes[desktop.Id].Select(p => p.Id));
            Assert.Equal(store.GetDesktopAttachments(desktop.Id).Select(a => a.AttachmentId),
                rows.Attachments[desktop.Id].Select(a => a.AttachmentId));
        }
    }

    /// <summary>A layout loaded through the batched read is the layout that was written.</summary>
    [Fact]
    public void LayoutService_ReloadsTheSameLayoutFromTheBatchedRead()
    {
        using var store = TempStore.Create();
        var writer = new LayoutService(store);
        var first = writer.CreateDesktop("one");
        var second = writer.CreateDesktop("two");
        writer.AddProcess(first, new DesktopProcess { Id = "p1", DesktopId = first, Name = "a", Type = "powershell" });
        writer.AddProcess(first, new DesktopProcess { Id = "p2", DesktopId = first, Name = "b", Type = "pty" });
        writer.AddProcess(second, new DesktopProcess { Id = "p3", DesktopId = second, Name = "c", Type = "powershell" });
        writer.SetForeground(first, "p2");
        writer.RecordAttachment(second, "att", DesktopAttachmentKinds.Pty, command: "htop", ownerProcessId: "p3");

        var reloaded = new LayoutService(store).GetLayout();

        var one = Assert.Single(reloaded.Desktops, d => d.Id == first);
        Assert.Equal(["p1", "p2"], one.Processes.Select(p => p.Id));
        Assert.Equal("p2", one.ForegroundProcessId);
        var two = Assert.Single(reloaded.Desktops, d => d.Id == second);
        Assert.Equal("p3", Assert.Single(two.Processes).Id);
        Assert.Equal("att", Assert.Single(two.Attachments!).Id);
    }
}
