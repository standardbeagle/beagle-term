using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration 10: a desktop-level PTY process records the daemon process it runs under, the daemon
/// instance that owned it, and the session key it was spawned under — the three facts an inline PTY
/// attachment already carries — so restore can verify it instead of keeping an inert tile forever.
/// </summary>
public sealed class DesktopProcessDaemonLinkageTests
{
    private static DesktopProcess PtyTile(string id, string desktopId) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = "htop",
        Type = "pty",
        Command = "htop",
        CreatedAt = DateTime.UtcNow,
    };

    [Fact]
    public void Upgrade_FromV9_AddsNullableColumns_AndKeepsExistingRowsAsLegacy()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(9);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d1', 'Desktop 1', 0, 1, @t, @t);
                INSERT INTO desktop_processes (id, desktop_id, name, type, command, created_at)
                VALUES ('old-pty', 'd1', 'top', 'pty', 'top', @t);
                """;
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = fixture.OpenStore();

        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        var row = fixture.GetRawRow("desktop_processes", "id", "old-pty");
        Assert.NotNull(row);
        Assert.True(row!.ContainsKey("daemon_process_id"));
        Assert.True(row.ContainsKey("daemon_instance_id"));
        Assert.True(row.ContainsKey("session_key"));

        // A pre-migration row has no answer, and must read as "unknown" — restore keeps it inert.
        var legacy = store.GetDesktopProcess("old-pty");
        Assert.NotNull(legacy);
        Assert.Equal("top", legacy!.Command);
        Assert.Null(legacy.DaemonProcessId);
        Assert.Null(legacy.DaemonInstanceId);
        Assert.Null(legacy.SessionKey);
    }

    [Fact]
    public void Upsert_RoundTripsTheLinkage()
    {
        using var store = TempStore.Create();
        store.UpsertDesktop(new Desktop { Id = "d1", Name = "D", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        store.UpsertDesktopProcess(PtyTile("tile", "d1") with
        {
            DaemonProcessId = "p-htop",
            DaemonInstanceId = "daemon-A",
            SessionKey = "tile",
        });

        var read = Assert.Single(store.GetProcessesForDesktop("d1"));
        Assert.Equal("p-htop", read.DaemonProcessId);
        Assert.Equal("daemon-A", read.DaemonInstanceId);
        Assert.Equal("tile", read.SessionKey);

        // An update replaces them (a restart rebinds the tile to a new process).
        store.UpsertDesktopProcess(read with { DaemonProcessId = "p-htop-2", DaemonInstanceId = "daemon-B" });
        var updated = store.GetDesktopProcess("tile")!;
        Assert.Equal("p-htop-2", updated.DaemonProcessId);
        Assert.Equal("daemon-B", updated.DaemonInstanceId);
    }

    [Fact]
    public void LayoutService_PersistsTheLinkage_AndReturnsItOnTheSnapshot()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;

        svc.AddProcess(d, PtyTile("tile", d) with
        {
            DaemonProcessId = "p-htop", DaemonInstanceId = "daemon-A", SessionKey = "tile",
        });

        var snap = svc.GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile");
        Assert.Equal("p-htop", snap.DaemonProcessId);
        Assert.Equal("daemon-A", snap.DaemonInstanceId);
        Assert.Equal("tile", snap.SessionKey);

        // A fresh service over the same store — what a GUI restart does — loads them back.
        var reloaded = new LayoutService(store).GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile");
        Assert.Equal("p-htop", reloaded.DaemonProcessId);
        Assert.Equal("daemon-A", reloaded.DaemonInstanceId);
        Assert.Equal("tile", reloaded.SessionKey);
    }

    [Fact]
    public void LayoutService_UpdateProcess_RecordsTheLinkageOnceTheDaemonNamesIt()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, PtyTile("tile", d));

        svc.UpdateProcess("tile", daemonProcessId: "p-htop", daemonInstanceId: "daemon-A", sessionKey: "tile");

        var persisted = store.GetDesktopProcess("tile")!;
        Assert.Equal("p-htop", persisted.DaemonProcessId);
        Assert.Equal("daemon-A", persisted.DaemonInstanceId);
        Assert.Equal("tile", persisted.SessionKey);

        // A state-only update leaves the linkage alone.
        svc.UpdateProcess("tile", state: "backgrounded");
        Assert.Equal("p-htop", store.GetDesktopProcess("tile")!.DaemonProcessId);
        Assert.Equal("daemon-A", store.GetDesktopProcess("tile")!.DaemonInstanceId);
    }

    [Fact]
    public void LayoutService_NewProcessIdWithoutAnInstance_DoesNotInheritTheOldOwner()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, PtyTile("tile", d) with
        {
            DaemonProcessId = "p-old", DaemonInstanceId = "daemon-A", SessionKey = "tile",
        });

        svc.UpdateProcess("tile", daemonProcessId: "p-new");

        // Stamping the new process with the old daemon would claim an owner nobody observed, and
        // could turn a restart casualty into an "exit" that deletes the tile.
        var p = store.GetDesktopProcess("tile")!;
        Assert.Equal("p-new", p.DaemonProcessId);
        Assert.Null(p.DaemonInstanceId);
        Assert.Equal("tile", p.SessionKey);
    }

    [Fact]
    public void LayoutService_ReAddWithoutTheLinkage_KeepsWhatWasRecorded()
    {
        using var store = TempStore.Create();
        var svc = new LayoutService(store);
        var d = svc.GetLayout().Desktops[0].Id;
        svc.AddProcess(d, PtyTile("tile", d) with
        {
            DaemonProcessId = "p-htop", DaemonInstanceId = "daemon-A", SessionKey = "tile",
        });

        // The frontend re-sends a process for a move or rename without the linkage.
        svc.AddProcess(d, PtyTile("tile", d) with { Name = "renamed" });

        var p = store.GetDesktopProcess("tile")!;
        Assert.Equal("renamed", p.Name);
        Assert.Equal("p-htop", p.DaemonProcessId);
        Assert.Equal("daemon-A", p.DaemonInstanceId);
        Assert.Equal("tile", p.SessionKey);
    }
}
