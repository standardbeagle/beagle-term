using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// A desktop's home machine (core-state UI, Decision 3) is stored with the desktop: the host of its FIRST terminal,
/// fixed when that terminal is added, changed only by the user. It used to be derived in the window from whichever
/// terminal was first at the moment, so closing that terminal moved the home and flipped the chips on every tile.
/// </summary>
public sealed class DesktopHomeHostTests
{
    private static DesktopProcess Proc(string id, string desktopId, string type = "powershell", string? kind = null, string? uri = null,
        DateTime? at = null) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = id,
        Type = type,
        SourceKind = kind,
        SourceUri = uri,
        CreatedAt = at ?? DateTime.UtcNow,
    };

    [Fact]
    public void TheFirstTerminalNamesTheHome_AndClosingItDoesNotMoveIt()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.CreateDesktop("work");
        Assert.Null(svc.GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);

        // A page is the view of something else: it runs nowhere of its own and names no home.
        svc.AddProcess(d, Proc("page", d, type: "browser"));
        Assert.Null(svc.GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);
        // A panel peeled out of a pane's tabs likewise (model pane-tabs).
        svc.AddProcess(d, Proc("panel", d, type: "panel"));
        Assert.Null(svc.GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);

        svc.AddProcess(d, Proc("a", d, kind: "workspace", uri: "workspace://dev@buildhost3"));
        svc.AddProcess(d, Proc("b", d, kind: "local"));
        Assert.Equal("workspace://dev@buildhost3", svc.GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);

        svc.RemoveProcess("a");
        Assert.Equal("workspace://dev@buildhost3", svc.GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);
        Assert.Equal("workspace://dev@buildhost3", new LayoutService(store).GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);
    }

    [Fact]
    public void ALocalTerminalIsRecordedAsLocal()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.CreateDesktop("here");
        svc.AddProcess(d, Proc("sh", d, kind: "local", uri: null));
        Assert.Equal(DesktopHomeHost.Local, svc.GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);
    }

    [Fact]
    public void OnlyTheUserChangesIt_AndTheChoiceSurvivesARestart()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.CreateDesktop("work");
        svc.AddProcess(d, Proc("a", d, kind: "local"));

        Assert.True(svc.SetHomeHost(d, "wsl://Ubuntu"));
        Assert.False(svc.SetHomeHost(d, ""));
        Assert.False(svc.SetHomeHost("nope", "local"));
        // A rename persists the desktop row from memory: it must not write the home back to an older value.
        svc.RenameDesktop(d, "renamed");

        Assert.Equal("wsl://Ubuntu", new LayoutService(store).GetLayout().Desktops.Single(x => x.Id == d).HomeHostKey);
    }

    [Fact]
    public void Upgrade_FromV23_BackfillsEachDesktopOnceFromItsOldestSurvivingTerminal()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(23);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d1', 'Desktop 1', 0, 1, @t, @t), ('d2', 'empty', 1, 0, @t, @t);
                INSERT INTO desktop_processes (id, desktop_id, name, type, source_kind, source_uri, sort_order, created_at)
                VALUES ('page', 'd1', 'docs', 'browser', NULL, NULL, 0, @early),
                       ('wsl', 'd1', 'bash', 'pty', 'wsl', 'wsl://Ubuntu', 1, @mid),
                       ('loc', 'd1', 'pwsh', 'powershell', 'local', NULL, 2, @t);
                """;
            cmd.Parameters.AddWithValue("@early", DateTime.UtcNow.AddHours(-3).ToString("o"));
            cmd.Parameters.AddWithValue("@mid", DateTime.UtcNow.AddHours(-2).ToString("o"));
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        var store = fixture.OpenStore();
        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        var svc = new LayoutService(store);

        Assert.Equal("wsl://Ubuntu", svc.GetLayout().Desktops.Single(x => x.Id == "d1").HomeHostKey);
        Assert.Null(svc.GetLayout().Desktops.Single(x => x.Id == "d2").HomeHostKey);
        // Written, not re-derived: the terminal that named it can go and the home stays.
        Assert.Equal("wsl://Ubuntu", store.GetDesktop("d1")!.HomeHostKey);
        svc.RemoveProcess("wsl");
        Assert.Equal("wsl://Ubuntu", new LayoutService(store).GetLayout().Desktops.Single(x => x.Id == "d1").HomeHostKey);
    }
}
