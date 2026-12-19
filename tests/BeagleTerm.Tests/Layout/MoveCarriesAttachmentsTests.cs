using BeagleTerm.Layout;
using BeagleTerm.Store;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// A process's session attachments (inline PTYs, agent chats) live where the process lives. Moving
/// a PowerShell tab that runs claude inline used to leave the claude row on the old desktop, so
/// shutting that desktop down stopped work that was now on screen somewhere else.
/// </summary>
public sealed class MoveCarriesAttachmentsTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"beagle-move-attach-{Guid.NewGuid():N}.db");
    private readonly SessionStore _store;

    public MoveCarriesAttachmentsTests() => _store = new SessionStore(TempStore.Migrated(_dbPath));

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private static DesktopProcess Proc(string id, string desktopId) => new()
    {
        Id = id, DesktopId = desktopId, Name = id, Type = "powershell",
    };

    /// <summary>Desktop A holds process P, running an inline PTY, a claude chat and an ACP chat,
    /// beside a widget panel P spawned. Desktop B is empty.</summary>
    private (LayoutService Svc, string A, string B) Arrange()
    {
        var svc = new LayoutService(_store);
        var a = svc.CreateDesktop("A", "desk-a");
        var b = svc.CreateDesktop("B", "desk-b");
        // Desktop A's console (its CLI) comes first: the CLI is never moved (docs/features/cli.md), so the process
        // these cases move is a second shell beside it.
        svc.AddProcess(a, Proc("CLI", a));
        svc.AddProcess(a, Proc("P", a));
        svc.RecordAttachment(a, "pty-1", DesktopAttachmentKinds.Pty, command: "vim", ownerProcessId: "P");
        svc.RecordAttachment(a, "claude-1", DesktopAttachmentKinds.Claude, command: "claude", ownerProcessId: "P");
        svc.RecordAttachment(a, "acp-1", DesktopAttachmentKinds.Acp, command: "opencode", ownerProcessId: "P");
        svc.RecordAttachment(a, "widget-1", DesktopAttachmentKinds.Widget, ownerProcessId: "P",
            payload: """{"widgetKind":"gitStatus","repoPath":"/r"}""");
        return (svc, a, b);
    }

    private static IReadOnlyList<string> AttachmentIds(LayoutSnapshot layout, string desktopId) =>
        layout.Desktops.Single(d => d.Id == desktopId).Attachments!.Select(x => x.Id).OrderBy(x => x).ToList();

    private static readonly string[] Sessions = ["acp-1", "claude-1", "pty-1"];

    [Fact]
    public void MoveProcess_CarriesItsSessionAttachments_AndLeavesTheDesktopsBindings()
    {
        var (svc, a, b) = Arrange();

        Assert.Equal(a, svc.MoveProcess("P", b));

        // Durable, not just in memory: a fresh service over the same store sees the same thing.
        foreach (var layout in new[] { svc.ListDesktops(), new LayoutService(_store).ListDesktops() })
        {
            Assert.Equal(Sessions, AttachmentIds(layout, b));
            Assert.Equal(["widget-1"], AttachmentIds(layout, a));
        }
    }

    [Fact]
    public void AddProcessOntoAnotherDesktop_IsAMove_AndCarriesTheSameAttachments()
    {
        // The frontend's moveProcessToDesktop (and tmux break-pane / join-pane through it) re-adds
        // the process on the target desktop rather than calling moveProcess.
        var (svc, a, b) = Arrange();

        svc.AddProcess(b, Proc("P", b));

        var layout = new LayoutService(_store).ListDesktops();
        Assert.Equal(Sessions, AttachmentIds(layout, b));
        Assert.Equal(["widget-1"], AttachmentIds(layout, a));
    }

    [Fact]
    public void ShuttingDownTheOldDesktop_LeavesTheMovedWorkRecorded()
    {
        var (svc, a, b) = Arrange();
        svc.MoveProcess("P", b);

        var oldDesktop = svc.ListDesktops().Desktops.Single(d => d.Id == a);
        // What DesktopShutdown is handed: nothing of P's left to stop on A (its console stays; it is never moved).
        Assert.DoesNotContain(oldDesktop.Processes, p => p.Id == "P");
        Assert.DoesNotContain(oldDesktop.Attachments!, x => DesktopAttachmentKinds.IsSession(x.Kind));

        svc.ShutdownDesktop(a, oldDesktop);

        var after = new LayoutService(_store).ListDesktops();
        Assert.DoesNotContain(after.Desktops, d => d.Id == a);
        Assert.Equal(Sessions, AttachmentIds(after, b));
    }

    [Fact]
    public void AReRecordNamingTheOldDesktop_FollowsTheOwnerInstead()
    {
        // A chat that rebinds after the move still knows the desktop it was born under.
        var (svc, a, b) = Arrange();
        svc.MoveProcess("P", b);

        svc.RecordAttachment(a, "claude-1", DesktopAttachmentKinds.Claude, command: "claude", ownerProcessId: "P");

        var layout = new LayoutService(_store).ListDesktops();
        Assert.Equal(Sessions, AttachmentIds(layout, b));
        Assert.Equal(["widget-1"], AttachmentIds(layout, a));
    }

    [Fact]
    public void AnAttachmentWhoseOwnerIsOnNoDesktop_StaysWhereItIs()
    {
        // Removed owner: restore's adoption owns it; the layout must not guess a new home.
        var (svc, a, b) = Arrange();
        svc.RemoveProcess("P");

        svc.RecordAttachment(a, "pty-2", DesktopAttachmentKinds.Pty, command: "top", ownerProcessId: "P");

        var layout = new LayoutService(_store).ListDesktops();
        Assert.Contains("pty-2", AttachmentIds(layout, a));
        Assert.Empty(AttachmentIds(layout, b));
    }

    [Fact]
    public void RowsStrandedByAnOlderMove_AreRepairedOnLoad_AndLogged()
    {
        var (svc, a, b) = Arrange();
        svc.MoveProcess("P", b);
        // Put the rows back where a build before this fix left them: on A, owner on B.
        using (var c = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE desktop_attachments SET desktop_id = @a WHERE owner_process_id = 'P'";
            cmd.Parameters.AddWithValue("@a", a);
            Assert.Equal(4, cmd.ExecuteNonQuery());
        }

        var log = new List<string>();
        var repaired = new LayoutService(_store, log.Add).ListDesktops();

        Assert.Equal(Sessions, AttachmentIds(repaired, b));
        // The widget is the desktop's own binding: a repair never moves a non-session row.
        Assert.Equal(["widget-1"], AttachmentIds(repaired, a));
        Assert.Equal(3, log.Count(l => l.Contains("stranded")));
        // Written through, so the next reader needs no repair.
        var quiet = new List<string>();
        Assert.Equal(Sessions, AttachmentIds(new LayoutService(_store, quiet.Add).ListDesktops(), b));
        Assert.Empty(quiet);
    }
}
