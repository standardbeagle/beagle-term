using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration 20: a process row records where the process was last seen working (its directory and
/// repository, as JSON the window sent). A terminal whose host is down keeps its project in the
/// Projects lens instead of falling to "Unknown repository" — the place used to be read only from
/// the live session.
/// </summary>
public sealed class DesktopProcessPlaceTests
{
    private const string Place = """{"cwd":"/w/app/src","repo":{"state":"repo","root":"/w/app","originUrl":"github.com/acme/app"}}""";

    private static DesktopProcess Shell(string id, string desktopId) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = "pwsh",
        Type = "powershell",
        CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public void Upgrade_FromV19_AddsANullablePlace_AndKeepsTheRow()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(19);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d1', 'Desktop 1', 0, 1, @t, @t);
                INSERT INTO desktop_processes (id, desktop_id, name, type, created_at)
                VALUES ('old', 'd1', 'pwsh', 'powershell', @t);
                """;
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        var store = fixture.OpenStore();

        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        Assert.Null(store.GetDesktopProcess("old")!.Place);
    }

    [Fact]
    public void Persists_AcrossARestart_AndAReAddOrUpdateThatDoesNotSayKeepsIt()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Shell("p", d));
        svc.UpdateProcess("p", place: Place);

        // A move or rename re-sends the process without its place; a state change says nothing of it.
        svc.AddProcess(d, Shell("p", d));
        svc.UpdateProcess("p", state: "detached");
        Assert.Equal(Place, store.GetDesktopProcess("p")!.Place);

        var reloaded = new LayoutService(store).GetLayout().Desktops[0].Processes.Single(p => p.Id == "p");
        Assert.Equal(Place, reloaded.Place);
    }

    [Fact]
    public void APlaceThatIsNotABoundedJsonObjectIsNotStored()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Shell("p", d) with { Place = "not json" });
        Assert.Null(store.GetDesktopProcess("p")!.Place);
        svc.UpdateProcess("p", place: "[1,2]");
        Assert.Null(store.GetDesktopProcess("p")!.Place);
        svc.UpdateProcess("p", place: "{\"cwd\":\"" + new string('a', ProcessPlaces.MaxChars) + "\"}");
        Assert.Null(store.GetDesktopProcess("p")!.Place);
    }
}
