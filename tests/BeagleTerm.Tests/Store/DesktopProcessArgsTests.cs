using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration 11: a desktop-level PTY records the argv it was started with, as a JSON string array,
/// so a restart relaunches the same command. Before this the args were dropped at creation and
/// restore re-split the command on whitespace — which loses any quoted argument.
/// </summary>
public sealed class DesktopProcessArgsTests
{
    private static DesktopProcess PtyTile(string id, string desktopId) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = "pwsh",
        Type = "pty",
        Command = "pwsh",
        CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public void Upgrade_FromV10_AddsANullableArgsColumn_AndKeepsExistingRows()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(10);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d1', 'Desktop 1', 0, 1, @t, @t);
                INSERT INTO desktop_processes
                    (id, desktop_id, name, type, command, created_at,
                     daemon_process_id, daemon_instance_id, session_key)
                VALUES ('old-pty', 'd1', 'htop', 'pty', 'htop', @t, 'p-1', 'daemon-A', 'old-pty');
                """;
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = fixture.OpenStore();

        Assert.Equal(11, store.GetSchemaVersion());
        var row = fixture.GetRawRow("desktop_processes", "id", "old-pty");
        Assert.NotNull(row);
        Assert.True(row!.ContainsKey("args_json"));

        // The upgrade is additive: every fact the old row carried is still there, and the new
        // column reads as "no args recorded", not as an empty argv.
        var legacy = store.GetDesktopProcess("old-pty")!;
        Assert.Equal("htop", legacy.Command);
        Assert.Equal("p-1", legacy.DaemonProcessId);
        Assert.Equal("daemon-A", legacy.DaemonInstanceId);
        Assert.Null(legacy.Args);
    }

    [Fact]
    public void Upsert_RoundTripsArgs_IncludingOnesWithSpaces()
    {
        using var store = TempStore.Create();
        store.UpsertDesktop(new Desktop { Id = "d1", Name = "D", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        string[] args = ["-NoLogo", "-Command", "Write-Output 'two words'; Read-Host"];
        store.UpsertDesktopProcess(PtyTile("tile", "d1") with { Args = args });

        var read = Assert.Single(store.GetProcessesForDesktop("d1"));
        Assert.Equal(args, read.Args);
    }

    [Fact]
    public void Upsert_DistinguishesNoArgsFromEmptyArgs()
    {
        using var store = TempStore.Create();
        store.UpsertDesktop(new Desktop { Id = "d1", Name = "D", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        store.UpsertDesktopProcess(PtyTile("none", "d1"));
        store.UpsertDesktopProcess(PtyTile("empty", "d1") with { Args = [] });

        Assert.Null(store.GetDesktopProcess("none")!.Args);
        Assert.Empty(store.GetDesktopProcess("empty")!.Args!);
    }

    [Fact]
    public void Read_MalformedArgsJson_ReadsAsNoArgs_RatherThanFailingTheLayout()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(11);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d1', 'Desktop 1', 0, 1, @t, @t);
                INSERT INTO desktop_processes (id, desktop_id, name, type, command, created_at, args_json)
                VALUES ('bad', 'd1', 'x', 'pty', 'x', @t, 'not json');
                """;
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = fixture.OpenStore();

        var p = store.GetDesktopProcess("bad")!;
        Assert.Equal("x", p.Command);
        Assert.Null(p.Args);
    }

    [Fact]
    public void LayoutService_PersistsArgs_AndReturnsThemOnTheSnapshot_AcrossARestart()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;

        svc.AddProcess(d, PtyTile("tile", d) with { Args = ["-NoLogo", "-NoProfile"] });

        Assert.Equal(["-NoLogo", "-NoProfile"], svc.GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile").Args);

        var reloaded = new LayoutService(store).GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile");
        Assert.Equal(["-NoLogo", "-NoProfile"], reloaded.Args);
    }

    [Fact]
    public void LayoutService_ReAddWithoutArgs_KeepsTheRecordedArgs()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, PtyTile("tile", d) with { Args = ["-NoLogo"] });

        // The frontend re-sends a process for a move or rename without its args.
        svc.AddProcess(d, PtyTile("tile", d) with { Name = "renamed" });

        var p = store.GetDesktopProcess("tile")!;
        Assert.Equal("renamed", p.Name);
        Assert.Equal(["-NoLogo"], p.Args);
    }

    [Fact]
    public void LayoutService_UpdateProcess_LeavesArgsAlone()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, PtyTile("tile", d) with { Args = ["-NoLogo"] });

        svc.UpdateProcess("tile", daemonProcessId: "p-1", daemonInstanceId: "daemon-A", sessionKey: "tile");

        Assert.Equal(["-NoLogo"], store.GetDesktopProcess("tile")!.Args);
    }
}
