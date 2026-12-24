using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// Desktop attachments: everything a desktop displays that is not one of its processes — an inline
/// PTY, an agent chat, a widget panel. One table, one record/forget pair, discriminated by kind.
/// </summary>
public sealed class AttachmentTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("attach");
    private string _dbPath => _temp.File("attach.db");
    private readonly SessionStore _store;

    public AttachmentTests() => _store = new SessionStore(TempStore.Migrated(_dbPath));

    public void Dispose()
    {
        _store.Dispose();
        _temp.Dispose();
    }

    private (LayoutService Svc, string DesktopId) NewLayout()
    {
        var svc = new LayoutService(_store);
        return (svc, svc.GetLayout().Desktops[0].Id);
    }

    private static IReadOnlyList<AttachmentSnapshot> AttachmentsOf(LayoutSnapshot layout, string desktopId)
        => layout.Desktops.Single(d => d.Id == desktopId).Attachments!;

    // -- Sessions -------------------------------------------------------------

    [Fact]
    public void PtyAttachment_SurvivesRestart_SoRestoreCanReattach()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "proc-77", DesktopAttachmentKinds.Pty,
            command: "top", ownerProcessId: "owner-1",
            sourceKind: "wsl", sourceUri: "wsl://Ubuntu-24.04");

        // Simulate a GUI restart: a fresh service over the same store.
        var attachment = Assert.Single(AttachmentsOf(new LayoutService(_store).GetLayout(), desktopId));
        Assert.Equal("proc-77", attachment.Id);
        Assert.Equal(DesktopAttachmentKinds.Pty, attachment.Kind);
        Assert.Equal("top", attachment.Command);
        Assert.Equal("owner-1", attachment.OwnerProcessId);
        Assert.Equal("wsl", attachment.SourceKind);
        Assert.Equal("wsl://Ubuntu-24.04", attachment.SourceUri);
    }

    [Fact]
    public void ForgetAttachment_RemovesIt_SoADeadSessionIsNotResurrected()
    {
        var (svc, desktopId) = NewLayout();
        svc.RecordAttachment(desktopId, "proc-77", DesktopAttachmentKinds.Pty,
            command: "top", sourceKind: "ssh", sourceUri: "workspace://host");

        svc.ForgetAttachment("proc-77");

        Assert.Empty(AttachmentsOf(new LayoutService(_store).GetLayout(), desktopId));
    }

    [Fact]
    public void RecordAttachment_IsIdempotentPerId()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "proc-77", DesktopAttachmentKinds.Pty,
            command: "top", ownerProcessId: "owner-1", sourceKind: "wsl", sourceUri: "wsl://Ubuntu");
        svc.RecordAttachment(desktopId, "proc-77", DesktopAttachmentKinds.Pty,
            command: "htop", ownerProcessId: "owner-2", sourceKind: "wsl", sourceUri: "wsl://Ubuntu");

        var attachment = Assert.Single(AttachmentsOf(svc.GetLayout(), desktopId));
        Assert.Equal("htop", attachment.Command);
        Assert.Equal("owner-2", attachment.OwnerProcessId);
    }

    [Fact]
    public void RecordAttachment_KeepsDesktopsIndependent()
    {
        var (svc, first) = NewLayout();
        var second = svc.CreateDesktop("Second");

        svc.RecordAttachment(first, "proc-a", DesktopAttachmentKinds.Pty, command: "top");
        svc.RecordAttachment(second, "proc-b", DesktopAttachmentKinds.Pty, command: "htop");

        var layout = svc.GetLayout();
        Assert.Equal("proc-a", Assert.Single(AttachmentsOf(layout, first)).Id);
        Assert.Equal("proc-b", Assert.Single(AttachmentsOf(layout, second)).Id);
    }

    [Fact]
    public void ClosingADesktop_DropsItsAttachments()
    {
        var svc = new LayoutService(_store);
        svc.GetLayout();
        var doomed = svc.CreateDesktop("Doomed");
        svc.RecordAttachment(doomed, "proc-x", DesktopAttachmentKinds.Pty, command: "top");

        svc.ShutdownDesktop(doomed);

        var layout = new LayoutService(_store).GetLayout();
        Assert.DoesNotContain(layout.Desktops, d => d.Id == doomed);
        Assert.All(layout.Desktops, d => Assert.Empty(d.Attachments!));
    }

    /// <summary>
    /// Kind is what tells restore which path to take. A row restored down the wrong path is looked
    /// up in an id-space that does not contain it and is silently dropped, so it must round-trip
    /// exactly — never be defaulted away.
    /// </summary>
    [Fact]
    public void Kind_RoundTripsPerAttachment()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "pty-1", DesktopAttachmentKinds.Pty, command: "top");
        svc.RecordAttachment(desktopId, "acp-1", DesktopAttachmentKinds.Acp, command: "/acp");
        svc.RecordAttachment(desktopId, "panel-1", DesktopAttachmentKinds.Widget);

        var byId = AttachmentsOf(new LayoutService(_store).GetLayout(), desktopId)
            .ToDictionary(a => a.Id, a => a.Kind);

        Assert.Equal(DesktopAttachmentKinds.Pty, byId["pty-1"]);
        Assert.Equal(DesktopAttachmentKinds.Acp, byId["acp-1"]);
        Assert.Equal(DesktopAttachmentKinds.Widget, byId["panel-1"]);
    }

    /// <summary>
    /// A re-record that only means to refresh the owner must not blank out fields it omitted —
    /// a later update erasing the daemon id would destroy the evidence restore needs to tell an
    /// exited session from a daemon restart.
    /// </summary>
    [Fact]
    public void ReRecord_DoesNotEraseOmittedDaemonIdOrPayload()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "a-1", DesktopAttachmentKinds.Widget,
            daemonInstanceId: "daemon-1", payload: """{"repoPath":"/src/api"}""");
        svc.RecordAttachment(desktopId, "a-1", DesktopAttachmentKinds.Widget, ownerProcessId: "proc-9");

        var attachment = Assert.Single(AttachmentsOf(svc.GetLayout(), desktopId));
        Assert.Equal("proc-9", attachment.OwnerProcessId);
        Assert.Equal("daemon-1", attachment.DaemonInstanceId);
        Assert.Contains("/src/api", attachment.Payload);
    }

    [Fact]
    public void CreationOrderIsPreserved_BecauseRestorePicksTheNewest()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "first", DesktopAttachmentKinds.Acp, command: "a");
        svc.RecordAttachment(desktopId, "second", DesktopAttachmentKinds.Acp, command: "b");
        // Re-recording the first must not promote it: created-at is the ordering, not touched-at.
        svc.RecordAttachment(desktopId, "first", DesktopAttachmentKinds.Acp, command: "a2");

        var ids = AttachmentsOf(new LayoutService(_store).GetLayout(), desktopId)
            .Select(a => a.Id).ToArray();
        Assert.Equal(new[] { "first", "second" }, ids);
    }

    // -- Widget panels: an attachment that is not a session --------------------

    /// <summary>
    /// A widget panel has no session id, no command, and no daemon that owns it. It is a binding —
    /// which repository, on which host — and that is exactly what has to survive a restart.
    /// </summary>
    [Fact]
    public void WidgetPanel_PersistsItsBinding_WithNoSessionFields()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "panel-1", DesktopAttachmentKinds.Widget,
            ownerProcessId: "proc-1",
            payload: """{"widgetKind":"gitStatus","repoPath":"/home/jdoe/api"}""");

        var attachment = Assert.Single(AttachmentsOf(new LayoutService(_store).GetLayout(), desktopId));
        Assert.Equal(DesktopAttachmentKinds.Widget, attachment.Kind);
        Assert.Null(attachment.Command);
        Assert.Null(attachment.DaemonInstanceId);
        Assert.Equal("proc-1", attachment.OwnerProcessId);
        Assert.Contains("gitStatus", attachment.Payload);
        Assert.Contains("/home/jdoe/api", attachment.Payload);
    }

    /// <summary>
    /// Two panels on two repositories are two attachments. Collapsing them would be the same bug
    /// as a panel following the session cwd: one row describing a repository it no longer shows.
    /// </summary>
    [Fact]
    public void TwoReposAreTwoPanels()
    {
        var (svc, desktopId) = NewLayout();

        svc.RecordAttachment(desktopId, "panel-api", DesktopAttachmentKinds.Widget,
            payload: """{"widgetKind":"gitStatus","repoPath":"/src/api"}""");
        svc.RecordAttachment(desktopId, "panel-web", DesktopAttachmentKinds.Widget,
            payload: """{"widgetKind":"gitStatus","repoPath":"/src/web"}""");

        var attachments = AttachmentsOf(new LayoutService(_store).GetLayout(), desktopId);
        Assert.Equal(2, attachments.Count);
        Assert.Contains(attachments, a => a.Payload!.Contains("/src/api"));
        Assert.Contains(attachments, a => a.Payload!.Contains("/src/web"));
    }

    [Fact]
    public void IsSession_SeparatesWhatMustBeVerifiedFromWhatCannotBe()
    {
        Assert.True(DesktopAttachmentKinds.IsSession(DesktopAttachmentKinds.Pty));
        Assert.True(DesktopAttachmentKinds.IsSession(DesktopAttachmentKinds.Acp));
        Assert.True(DesktopAttachmentKinds.IsSession(DesktopAttachmentKinds.Copilot));
        // A widget panel has nothing to verify against a daemon — it is a binding, not a session.
        Assert.False(DesktopAttachmentKinds.IsSession(DesktopAttachmentKinds.Widget));
    }

    // -- ShutdownDesktop reconciliation ---------------------------------------

    /// <summary>
    /// An editor's unsaved draft ticks over into its attachment payload on every keystroke
    /// (AGENTS.md: "the editor row also carries the unsaved draft in its payload"). A user still
    /// typing while the desktop is being shut down must not turn that into a failed shutdown —
    /// only NEW session-kind attachments (a live thing that needs verifying) count as work added
    /// during the stop.
    /// </summary>
    [Fact]
    public void ShutdownDesktop_EditorPayloadChangeDuringShutdown_DoesNotBlock()
    {
        var svc = new LayoutService(_store);
        var doomed = svc.CreateDesktop("Doomed");
        svc.RecordAttachment(doomed, "editor-1", DesktopAttachmentKinds.Editor,
            payload: """{"path":"/work/a.txt","draft":"hello"}""");

        var expected = svc.GetLayout().Desktops.Single(d => d.Id == doomed);

        // The user keeps typing; the draft in the payload changes after `expected` was captured.
        svc.RecordAttachment(doomed, "editor-1", DesktopAttachmentKinds.Editor,
            payload: """{"path":"/work/a.txt","draft":"hello world"}""");

        svc.ShutdownDesktop(doomed, expected);

        Assert.DoesNotContain(svc.GetLayout().Desktops, d => d.Id == doomed);
    }

    /// <summary>
    /// The opposite case: a brand-new session-kind attachment (an inline PTY here) appearing
    /// after `expected` was captured IS new work, and must still fail the shutdown — this is
    /// the case the reconciliation exists to catch.
    /// </summary>
    [Fact]
    public void ShutdownDesktop_NewSessionAttachmentDuringShutdown_StillBlocks()
    {
        var svc = new LayoutService(_store);
        var doomed = svc.CreateDesktop("Doomed");

        var expected = svc.GetLayout().Desktops.Single(d => d.Id == doomed);

        svc.RecordAttachment(doomed, "pty-new", DesktopAttachmentKinds.Pty, command: "top");

        var ex = Assert.Throws<InvalidOperationException>(() => svc.ShutdownDesktop(doomed, expected));
        Assert.Equal("Desktop work changed during shutdown", ex.Message);
        Assert.Contains(svc.GetLayout().Desktops, d => d.Id == doomed);
    }

    /// <summary>A terminal restarted while the stop ran: what its row names now is not what was ended.</summary>
    [Fact]
    public void ShutdownDesktop_TerminalRestartedDuringShutdown_StillBlocks()
    {
        var svc = new LayoutService(_store);
        var doomed = svc.CreateDesktop("Doomed");
        svc.AddProcess(doomed, new DesktopProcess
        {
            Id = "tile", DesktopId = doomed, Name = "deploy", Type = "pty", Command = "deploy", State = "running", DaemonProcessId = "p1",
        });
        var stopped = svc.GetLayout().Desktops.Single(d => d.Id == doomed);

        svc.UpdateProcess("tile", daemonProcessId: "p2");

        Assert.Throws<InvalidOperationException>(() => svc.ShutdownDesktop(doomed, stopped));
        Assert.Contains(svc.GetLayout().Desktops, d => d.Id == doomed);
        svc.ShutdownDesktop(doomed, svc.GetLayout().Desktops.Single(d => d.Id == doomed));
        Assert.DoesNotContain(svc.GetLayout().Desktops, d => d.Id == doomed);
    }

    /// <summary>A new widget panel binding is not a session either, so it must not block.</summary>
    [Fact]
    public void ShutdownDesktop_NewWidgetAttachmentDuringShutdown_DoesNotBlock()
    {
        var svc = new LayoutService(_store);
        var doomed = svc.CreateDesktop("Doomed");

        var expected = svc.GetLayout().Desktops.Single(d => d.Id == doomed);

        svc.RecordAttachment(doomed, "panel-new", DesktopAttachmentKinds.Widget,
            payload: """{"widgetKind":"gitStatus","repoPath":"/src/api"}""");

        svc.ShutdownDesktop(doomed, expected);

        Assert.DoesNotContain(svc.GetLayout().Desktops, d => d.Id == doomed);
    }
}
