using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration 19: a process records where its name came from — "user" (chosen) or "auto" (the line
/// it was launched under). The rail and the dock lead with a chosen name and with the project for an
/// automatic one; comparing the name with the command took an alias's launch line (`cdsp -c`, whose
/// row command is `claude`) for a choice.
/// </summary>
public sealed class DesktopProcessNameSourceTests
{
    private static DesktopProcess Tile(string id, string desktopId) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = "cdsp -c",
        Type = "pty",
        Command = "claude",
        CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public void Upgrade_FromV18_AddsANullableNameSource_AndKeepsTheRow()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(18);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d1', 'Desktop 1', 0, 1, @t, @t);
                INSERT INTO desktop_processes (id, desktop_id, name, type, command, created_at)
                VALUES ('old', 'd1', 'cdsp -c', 'pty', 'claude', @t);
                """;
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        var store = fixture.OpenStore();

        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        var legacy = store.GetDesktopProcess("old")!;
        Assert.Equal("cdsp -c", legacy.Name);
        // Unknown, not guessed: the GUI decides an older row by its shape.
        Assert.Null(legacy.NameSource);
    }

    [Fact]
    public void Persists_AcrossARestart_AndAReAddThatDoesNotSayKeepsIt()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Tile("tile", d) with { NameSource = ProcessNameSources.Auto });

        Assert.Equal("auto", svc.GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile").NameSource);

        // A move or restore re-sends the process without the source.
        svc.AddProcess(d, Tile("tile", d));
        Assert.Equal("auto", store.GetDesktopProcess("tile")!.NameSource);

        var reloaded = new LayoutService(store).GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile");
        Assert.Equal("auto", reloaded.NameSource);
    }

    [Fact]
    public void ARenameSaysUser_AndAnUpdateThatDoesNotSayLeavesItAlone()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Tile("tile", d) with { NameSource = ProcessNameSources.Auto });

        svc.UpdateProcess("tile", name: "release run", nameSource: "user");
        var p = store.GetDesktopProcess("tile")!;
        Assert.Equal(("release run", "user"), (p.Name, p.NameSource));

        // A browser panel's page title updates the name without a source: what was recorded stays.
        svc.UpdateProcess("tile", name: "Settings");
        Assert.Equal("user", store.GetDesktopProcess("tile")!.NameSource);
    }

    [Fact]
    public void AnUnknownSourceIsNotStored()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, Tile("tile", d) with { NameSource = "admin" });
        Assert.Null(store.GetDesktopProcess("tile")!.NameSource);
    }
}
