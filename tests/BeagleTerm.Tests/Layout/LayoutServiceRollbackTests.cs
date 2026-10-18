using Microsoft.Data.Sqlite;
using Xunit;
using BeagleTerm.Layout;
using BeagleTerm.Store;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// A removal whose persist fails must leave NOTHING behind: not the entry gone from memory, and
/// not the id queued for deletion. Both used to survive the failed transaction — the desktop was
/// already out of the in-memory list and its id still pending, so the next unrelated mutation
/// (a rename, a tab switch) quietly deleted it, while <c>desktop:shutdown</c> had just told the
/// user "The desktop was kept; reconnect it and retry".
///
/// <para>
/// The failure is injected the way a real one arrives: the database refuses the DELETE (a
/// trigger raising inside the transaction), so the rest of the store keeps working.
/// </para>
/// </summary>
public sealed class LayoutServiceRollbackTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"beagle-test-{Guid.NewGuid():N}.db");
    private readonly SessionStore _store;

    public LayoutServiceRollbackTests() => _store = new SessionStore(TempStore.Migrated(_dbPath));

    public void Dispose() => _store.Dispose();

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void RefuseDeletesFrom(string table)
        => Sql($"CREATE TRIGGER refuse_{table} BEFORE DELETE ON {table} BEGIN SELECT RAISE(ABORT, 'refused'); END;");

    private void AllowDeletesFrom(string table) => Sql($"DROP TRIGGER refuse_{table};");

    private static DesktopProcess Proc(string id, string desktopId) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = id,
        Type = "powershell",
    };

    [Fact]
    public void ShutdownDesktop_PersistFails_KeepsTheDesktop_AndNothingDeletesItLater()
    {
        var svc = new LayoutService(_store);
        var keep = svc.CreateDesktop("Kept");
        var other = svc.CreateDesktop("Other");

        RefuseDeletesFrom("desktops");
        Assert.ThrowsAny<Exception>(() => svc.ShutdownDesktop(keep));
        AllowDeletesFrom("desktops");

        // Still there for this instance...
        Assert.Contains(svc.GetLayout().Desktops, d => d.Id == keep);
        // ...and an unrelated mutation must not flush a removal that never happened.
        svc.RenameDesktop(other, "Renamed");
        Assert.Contains(_store.GetAllDesktops(), d => d.Id == keep);
        Assert.Contains(new LayoutService(_store).GetLayout().Desktops, d => d.Id == keep);
    }

    [Fact]
    public void ShutdownDesktop_PersistFails_LeavesItRetryable()
    {
        var svc = new LayoutService(_store);
        var target = svc.CreateDesktop("Target");
        svc.CreateDesktop("Other");

        RefuseDeletesFrom("desktops");
        Assert.ThrowsAny<Exception>(() => svc.ShutdownDesktop(target));
        AllowDeletesFrom("desktops");

        svc.ShutdownDesktop(target);

        Assert.DoesNotContain(_store.GetAllDesktops(), d => d.Id == target);
    }

    [Fact]
    public void RemoveProcess_PersistFails_KeepsTheProcess_AndNothingDeletesItLater()
    {
        var svc = new LayoutService(_store);
        var desktop = svc.CreateDesktop("D");
        svc.AddProcess(desktop, Proc("p1", desktop));
        svc.AddProcess(desktop, Proc("p2", desktop));

        RefuseDeletesFrom("desktop_processes");
        Assert.ThrowsAny<Exception>(() => svc.RemoveProcess("p1"));
        AllowDeletesFrom("desktop_processes");

        var processes = svc.GetLayout().Desktops.Single(d => d.Id == desktop).Processes;
        Assert.Equal(new[] { "p1", "p2" }, processes.Select(p => p.Id));

        svc.RenameDesktop(desktop, "Renamed");
        Assert.Contains(_store.GetProcessesForDesktop(desktop), p => p.Id == "p1");
    }
}
