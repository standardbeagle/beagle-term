using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Workspaces;

public sealed class WorkspaceHomeTests
{
    private const string Host = "workspace://me@box:22";

    private static LayoutService Seeded()
    {
        var layout = new LayoutService(TempStore.Create());
        layout.CreateDesktop("Remote work", "d-remote");
        layout.AddProcess("d-remote", new DesktopProcess
        {
            Id = "p-ssh", DesktopId = "d-remote", Name = "build", Type = "pty", Command = "htop",
            SourceKind = "workspace", SourceUri = Host,
            DaemonProcessId = "proc-9", DaemonInstanceId = "daemon-1", SessionKey = "p-ssh", Args = ["-d", "5"],
        });
        layout.AddProcess("d-remote", new DesktopProcess
        {
            Id = "p-local", DesktopId = "d-remote", Name = "scratch", Type = "pty", SourceKind = "local",
        });
        layout.RecordAttachment("d-remote", "w1", "widget", ownerProcessId: "p-ssh", payload: """{"repoPath":"/srv/app"}""");
        layout.RecordAttachment("d-remote", "w2", "widget", ownerProcessId: "p-local", payload: """{"repoPath":"C:\\src"}""");
        return layout;
    }

    [Fact]
    public void Export_KeepsWhatNamesARemoteResource_AndReportsWhatItLeavesBehind()
    {
        var record = WorkspaceHome.Export(Seeded().GetLayout(), "Work", "host-a", DateTimeOffset.UtcNow);

        var desktop = record.GetProperty("desktops").EnumerateArray().Single(d => d.GetProperty("id").GetString() == "d-remote");
        var process = desktop.GetProperty("processes").EnumerateArray().Single();
        Assert.Equal("p-ssh", process.GetProperty("id").GetString());
        Assert.Equal("proc-9", process.GetProperty("daemonProcessId").GetString());
        Assert.Equal(["-d", "5"], process.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        // The profile GUID is this install's; it must not travel.
        Assert.False(process.TryGetProperty("connectionProfileId", out _));

        Assert.Equal(["w1"], desktop.GetProperty("attachments").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.Equal(1, record.GetProperty("skipped").GetProperty("localProcesses").GetInt32());
        Assert.Equal(1, record.GetProperty("skipped").GetProperty("localAttachments").GetInt32());
    }

    [Fact]
    public void Import_OnACleanComputer_LeavesDetachedDesktopsRestoreCanReattach_WithoutTouchingTheActiveTab()
    {
        var record = WorkspaceHome.Export(Seeded().GetLayout(), "Work", "host-a", DateTimeOffset.UtcNow);

        var b = new LayoutService(TempStore.Create());
        var before = b.GetLayout().ActiveDesktopId;
        var result = WorkspaceHome.Import(b, record);

        Assert.Equal(["d-remote"], result.Imported);
        var after = b.GetLayout();
        Assert.Equal(before, after.ActiveDesktopId);
        var imported = after.Desktops.Single(d => d.Id == "d-remote");
        Assert.NotNull(imported.DetachedAt);
        var p = imported.Processes.Single();
        Assert.Equal("proc-9", p.DaemonProcessId);
        Assert.Equal("daemon-1", p.DaemonInstanceId);
        Assert.Equal(Host, p.SourceUri);
        Assert.Null(p.ConnectionProfileId);
        Assert.Contains("/srv/app", imported.Attachments!.Single().Payload);

        Assert.True(b.ReattachDesktop("d-remote"));
    }

    [Fact]
    public void Import_Twice_ChangesNothing()
    {
        var record = WorkspaceHome.Export(Seeded().GetLayout(), "Work", null, DateTimeOffset.UtcNow);
        var b = new LayoutService(TempStore.Create());
        WorkspaceHome.Import(b, record);

        var again = WorkspaceHome.Import(b, record);

        Assert.Empty(again.Imported);
        Assert.Equal(["d-remote"], again.AlreadyPresent);
        Assert.Single(b.GetLayout().Desktops.Single(d => d.Id == "d-remote").Processes);
    }

    [Theory]
    [InlineData("""{"version":99,"desktops":[]}""")]
    [InlineData("""[]""")]
    [InlineData("""{"desktops":[]}""")]
    public void Import_RefusesARecordItCannotReadWhole(string json)
    {
        var b = new LayoutService(TempStore.Create());
        Assert.Throws<ArgumentException>(() => WorkspaceHome.Import(b, JsonDocument.Parse(json).RootElement));
    }
}
