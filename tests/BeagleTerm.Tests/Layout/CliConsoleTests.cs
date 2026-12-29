using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Layout;

/// <summary>
/// The CLI frame's daemon half (docs/features/cli.md): one CLI per desktop decided on load (migration 22 plus the
/// once-per-desktop assignment), machine shells with sticky numbers, the accepted-command order, and the move trail.
/// </summary>
public sealed class CliConsoleTests
{
    private static DesktopProcess Proc(string id, string desktopId, string type = "powershell", string? uri = null) => new()
    {
        Id = id,
        DesktopId = desktopId,
        Name = id,
        Type = type,
        SourceUri = uri,
        CreatedAt = DateTime.UtcNow,
    };

    private static (SessionStore Store, LayoutService Layout, string Desktop) Fresh()
    {
        var store = TempStore.Create();
        var layout = new LayoutService(store);
        return (store, layout, layout.GetLayout().Desktops[0].Id);
    }

    private static DesktopSnapshot Desktop(LayoutService layout, string id) =>
        layout.ListDesktops().Desktops.Single(d => d.Id == id);

    private static string? RoleOf(LayoutService layout, string desktop, string process) =>
        Desktop(layout, desktop).Processes.Single(p => p.Id == process).Role;

    // -- Migration: fixtures with 0, 1 and 2+ consoles, written by an older schema ------------------

    private static SessionStoreFixture V21With(params (string Id, string Type, int Order)[] processes)
    {
        var fixture = SessionStoreFixture.AtSchemaVersion(21);
        using var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
            VALUES ('d1', 'Desktop 1', 0, 1, @t, @t);
            """;
        cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
        foreach (var (id, type, order) in processes)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO desktop_processes (id, desktop_id, name, type, sort_order, created_at)
                VALUES (@id, 'd1', @id, @type, @order, @t)
                """;
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@type", type);
            insert.Parameters.AddWithValue("@order", order);
            insert.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            insert.ExecuteNonQuery();
        }
        return fixture;
    }

    [Fact]
    public void Migration_NoConsole_NeedsACli_AndChangesNothingElse()
    {
        using var fixture = V21With(("tile", "pty", 0));
        var store = fixture.OpenStore();
        var layout = new LayoutService(store);

        var d = Desktop(layout, "d1");
        Assert.True(d.NeedsCli);
        Assert.Null(d.Processes.Single().Role);
        Assert.False(store.GetDesktopProcess("tile")!.IsCli);
    }

    [Fact]
    public void Migration_OneConsole_BecomesTheCli()
    {
        using var fixture = V21With(("tile", "pty", 0), ("shell", "powershell", 1));
        var store = fixture.OpenStore();
        var layout = new LayoutService(store);

        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        Assert.Equal(CliRoles.Cli, RoleOf(layout, "d1", "shell"));
        Assert.False(Desktop(layout, "d1").NeedsCli);
        Assert.True(store.GetDesktopProcess("shell")!.IsCli);
    }

    [Fact]
    public void Migration_SeveralConsoles_FirstInProcessOrderIsTheCli_OthersAreExtraShells_NothingDeleted()
    {
        using var fixture = V21With(("b", "powershell", 1), ("a", "powershell", 0), ("c", "powershell", 2), ("t", "pty", 3));
        var store = fixture.OpenStore();
        var layout = new LayoutService(store);

        Assert.Equal(CliRoles.Cli, RoleOf(layout, "d1", "a"));
        Assert.Equal(CliRoles.ExtraShell, RoleOf(layout, "d1", "b"));
        Assert.Equal(CliRoles.ExtraShell, RoleOf(layout, "d1", "c"));
        Assert.Null(RoleOf(layout, "d1", "t"));
        Assert.Equal(4, Desktop(layout, "d1").Processes.Count);
        Assert.True(store.GetDesktopProcess("a")!.IsCli);
        Assert.False(store.GetDesktopProcess("b")!.IsCli);
    }

    [Fact]
    public void Migration_IsIdempotent_OnceMarkedTheCliStays_EvenIfTheOrderChanges()
    {
        using var fixture = V21With(("a", "powershell", 0), ("b", "powershell", 1));
        var store = fixture.OpenStore();
        Assert.Equal(CliRoles.Cli, RoleOf(new LayoutService(store), "d1", "a"));

        // The user reorders the tabs: "b" is now first. The CLI was decided once and does not move.
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE desktop_processes SET sort_order = CASE id WHEN 'a' THEN 5 ELSE 0 END";
            cmd.ExecuteNonQuery();
        }
        var again = new LayoutService(store);
        Assert.Equal(CliRoles.Cli, RoleOf(again, "d1", "a"));
        Assert.Equal(CliRoles.ExtraShell, RoleOf(again, "d1", "b"));
    }

    [Fact]
    public void TwoMarkedRows_TheEarlierKeepsIt_TheOtherIsAnExtraShell_AndIsKept()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("a", d));
        layout.AddProcess(d, Proc("b", d));
        // An older window's cross-host move brought a second CLI here.
        store.SetProcessIsCli("b", true);

        var fresh = new LayoutService(store);
        Assert.Equal(CliRoles.Cli, RoleOf(fresh, d, "a"));
        Assert.Equal(CliRoles.ExtraShell, RoleOf(fresh, d, "b"));
        Assert.False(store.GetDesktopProcess("b")!.IsCli);
        Assert.NotNull(store.GetDesktopProcess("b"));
    }

    [Fact]
    public void ANewDesktopsFirstShellIsItsCli_AReAddDoesNotClearTheMark()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        Assert.Equal(CliRoles.Cli, RoleOf(layout, d, "cli"));
        // A rename re-sends the row without the mark.
        layout.AddProcess(d, Proc("cli", d) with { Name = "renamed" });
        Assert.True(store.GetDesktopProcess("cli")!.IsCli);
    }

    // -- Machine shells ----------------------------------------------------------------------------

    [Fact]
    public void MachineShells_GetStickyNumbers_OneShellPerMachine_AndAClosedNumberIsRetired()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));

        var b3 = layout.AddMachineShell("cli", "local", "u@buildhost3:22", Proc("s3", d));
        Assert.True(b3.Created);
        Assert.Equal(2, b3.Host.Number);
        Assert.Equal("u@buildhost3:22", b3.Settings.Target);

        // A second add for the same machine (two quick Enters) answers the same shell.
        var again = layout.AddMachineShell("cli", "local", "u@buildhost3:22", Proc("s3b", d));
        Assert.False(again.Created);
        Assert.Equal("s3", again.Host.ProcessId);
        Assert.Null(store.GetDesktopProcess("s3b"));

        Assert.Equal(CliRoles.MachineShell, RoleOf(layout, d, "s3"));
        Assert.Equal("cli", store.GetDesktopProcess("s3")!.ConsoleOf);

        var closed = layout.CloseMachineShell("cli", "u@buildhost3:22");
        Assert.Equal("s3", closed.Removed!.Id);
        Assert.Equal("local", closed.Settings.Target);
        Assert.Null(store.GetDesktopProcess("s3"));

        var b3Again = layout.AddMachineShell("cli", "local", "u@buildhost3:22", Proc("s3c", d));
        Assert.Equal(3, b3Again.Host.Number); // 2 is retired and leaves a gap
    }

    [Fact]
    public void TheHomeMachineCannotBeClosed_AndAnUnknownMachineCannotBeTargeted()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.EnsureConsole("cli", "local", ConsoleSettings.Pwsh);

        Assert.Equal("home-machine", Assert.Throws<ConsoleOpException>(() => layout.CloseMachineShell("cli", "local")).Reason);
        Assert.Equal("unknown-machine", Assert.Throws<ConsoleOpException>(() => layout.SetConsoleTarget("cli", "local", "elsewhere", null)).Reason);
        var target = layout.SetConsoleTarget("cli", "local", null, ConsoleSettings.PsBash);
        Assert.Equal(ConsoleSettings.PsBash, target.Settings.Shell);
        Assert.Equal("local", target.Settings.Target);
    }

    [Fact]
    public void ATargetMoveNobodyPressed_NeverUndoesANewerChoice()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.EnsureConsole("cli", "local", ConsoleSettings.Pwsh);
        layout.AddMachineShell("cli", "local", "dead", Proc("m2", d));
        layout.AddMachineShell("cli", "local", "b3", Proc("m3", d));

        // The target is b3 by now; the connect to "dead" fails and would send the line home.
        Assert.Equal("target-moved", Assert.Throws<ConsoleOpException>(
            () => layout.SetConsoleTarget("cli", "local", "local", null, ifTarget: "dead")).Reason);
        Assert.Equal("b3", layout.EnsureConsole("cli", "local").Settings.Target);

        Assert.Equal("local", layout.SetConsoleTarget("cli", "local", "local", null, ifTarget: "b3").Settings.Target);
    }

    [Fact]
    public void ConsoleOpsOnARowThatIsNotTheCli_AreRefused()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("extra", d));
        Assert.Equal("not-cli", Assert.Throws<ConsoleOpException>(() => layout.EnsureConsole("extra", "local")).Reason);
        Assert.Equal("unknown-console", Assert.Throws<ConsoleOpException>(() => layout.EnsureConsole("nope", "local")).Reason);
    }

    [Fact]
    public void FoldIntoCli_MakesTheExtraShellTheCliShellForItsMachine_UnlessTheCliHasOne()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("same", d));
        layout.AddProcess(d, Proc("other", d, uri: "workspace://u@site"));

        Assert.Equal("machine-taken", Assert.Throws<ConsoleOpException>(() => layout.FoldIntoCli("same", "local", "local")).Reason);
        var folded = layout.FoldIntoCli("other", "local", "u@site:22");
        Assert.Equal("other", folded.Host.ProcessId);
        Assert.Equal(CliRoles.MachineShell, RoleOf(layout, d, "other"));
        Assert.Equal(CliRoles.ExtraShell, RoleOf(layout, d, "same"));
    }

    // -- One machine under two keys ----------------------------------------------------------------

    [Theory]
    [InlineData("u@home", "u@home:22")]
    [InlineData("u@home:22", "u@home")]
    public void TheHomeMachine_IsRecognised_WithAndWithoutTheDefaultPort(string home, string asked)
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));

        var added = layout.AddMachineShell("cli", home, asked, Proc("dup", d));

        Assert.False(added.Created);
        Assert.Null(added.Host.ProcessId);
        Assert.Equal(home, added.Settings.Target);
        Assert.Equal(home, layout.SetConsoleTarget("cli", home, asked, null).Settings.Target);
        Assert.Equal(home, layout.AcceptConsoleCommand("cli", home, "r1", asked, "ls", ConsolePlaces.Inline).Entry.HostKey);
        Assert.Equal("home-machine", Assert.Throws<ConsoleOpException>(() => layout.CloseMachineShell("cli", asked)).Reason);
        // Another port is another machine.
        Assert.True(layout.AddMachineShell("cli", home, "u@home:2222", Proc("other", d)).Created);
    }

    [Fact]
    public void TheHomeMachine_IsRecognised_ByTheKeyItConnectedUnder()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.EnsureConsole("cli", "u@alias");

        // The port came from the ssh config, so only the connect told it.
        Assert.False(layout.AddMachineShell("cli", "u@alias:2222", "u@alias:2222", Proc("dup", d)).Created);
    }

    [Fact]
    public void AMachineAnOlderBuildStoredTwice_KeepsBothItsShells_EachUnderItsOwnKey()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "u@home", "u@other:22", Proc("dup", d));
        store.UpsertDesktopProcess(store.GetDesktopProcess("cli")! with
        {
            Console = new ConsoleSettings([new("u@home", 1), new("u@home:22", 2, "dup")], "u@home:22", ConsoleSettings.PsBash),
        });
        var loaded = new LayoutService(store);

        Assert.Equal("u@home", loaded.SetConsoleTarget("cli", "u@home:22", "u@home", null).Settings.Target);
        Assert.Equal("u@home:22", loaded.AcceptConsoleCommand("cli", "u@home:22", "r1", "u@home:22", "ls", ConsolePlaces.Inline).Entry.HostKey);
        Assert.Equal("dup", loaded.CloseMachineShell("cli", "u@home:22").Removed!.Id);
        Assert.Equal(1, loaded.AddMachineShell("cli", "u@home:22", "u@home:22", Proc("again", d)).Host.Number);
    }

    // -- The accepted-command order -----------------------------------------------------------------

    [Fact]
    public void Accept_HandsOutOneOrderAcrossMachines_AndIsIdempotentPerAcceptId()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@b3:22", Proc("s3", d));

        var first = layout.AcceptConsoleCommand("cli", "local", "r1", "local", "git status", ConsolePlaces.Inline);
        var second = layout.AcceptConsoleCommand("cli", "local", "r2", "u@b3:22", "cargo test", ConsolePlaces.Inline);
        var retry = layout.AcceptConsoleCommand("cli", "local", "r1", "local", "git status", ConsolePlaces.Inline);

        Assert.Equal(1, first.Entry.Seq);
        Assert.Equal(2, second.Entry.Seq);
        Assert.False(retry.Created);
        Assert.Equal(1, retry.Entry.Seq);
        Assert.Equal(ConsoleQueueStates.Waiting, second.Entry.State);

        // A second layout over the same store (another window, a restart) continues the same order.
        var third = new LayoutService(store).AcceptConsoleCommand("cli", "local", "r3", "local", "ls", ConsolePlaces.PaneRight);
        Assert.Equal(3, third.Entry.Seq);
        Assert.Equal([1L, 2L, 3L], layout.ReadConsole("cli").Queue.Select(e => e.Seq));
    }

    [Fact]
    public void Claim_IsACompareAndSet_SoAWaitingRowRunsOnce()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AcceptConsoleCommand("cli", "local", "r1", "local", "make", ConsolePlaces.Inline);

        var a = layout.MoveConsoleCommand("cli", "r1", ConsoleQueueStates.Waiting, ConsoleQueueStates.Started, "x1", null);
        var b = layout.MoveConsoleCommand("cli", "r1", ConsoleQueueStates.Waiting, ConsoleQueueStates.Started, "x2", null);
        Assert.True(a.Moved);
        Assert.False(b.Moved);
        Assert.Equal("x1", b.Entry.ExecutionId);
        // Nothing leaves started.
        Assert.False(layout.MoveConsoleCommand("cli", "r1", ConsoleQueueStates.Started, ConsoleQueueStates.Waiting, null, null).Moved);
    }

    [Fact]
    public void ClosingAMachine_CancelsItsWaitingRows_AndAnAcceptForAClosedMachineIsRefused()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@a:22", Proc("sa", d));
        layout.AcceptConsoleCommand("cli", "local", "r1", "u@a:22", "cargo test", ConsolePlaces.Inline);

        var closed = layout.CloseMachineShell("cli", "u@a:22");
        Assert.Equal(ConsoleQueueStates.Cancelled, Assert.Single(closed.Cancelled).State);
        Assert.Equal("unknown-machine",
            Assert.Throws<ConsoleOpException>(() => layout.AcceptConsoleCommand("cli", "local", "r2", "u@a:22", "ls", ConsolePlaces.Inline)).Reason);
        // The earlier accept is still answered on retry.
        Assert.False(layout.AcceptConsoleCommand("cli", "local", "r1", "u@a:22", "cargo test", ConsolePlaces.Inline).Created);
    }

    [Fact]
    public void ADispatchLease_RunsOnce_AndOneThatExpiresReadsAsUnknown_NeverWaitingAgain()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AcceptConsoleCommand("cli", "local", "r1", "local", "make", ConsolePlaces.Inline);
        layout.AcceptConsoleCommand("cli", "local", "r2", "local", "make test", ConsolePlaces.Inline);

        Assert.True(layout.MoveConsoleCommand("cli", "r1", ConsoleQueueStates.Waiting, ConsoleQueueStates.Dispatching, null, null).Moved);
        Assert.False(layout.MoveConsoleCommand("cli", "r1", ConsoleQueueStates.Waiting, ConsoleQueueStates.Dispatching, null, null).Moved);
        Assert.True(layout.MoveConsoleCommand("cli", "r1", ConsoleQueueStates.Dispatching, ConsoleQueueStates.Started, "x1", null).Moved);

        // A dispatcher that died ten minutes ago: its lease has ended.
        store.MoveConsoleCommand("cli", "r2", ConsoleQueueStates.Waiting, ConsoleQueueStates.Dispatching, null, null,
            DateTime.UtcNow.AddMinutes(-10), TimeSpan.FromSeconds(60));
        Assert.Equal(ConsoleQueueStates.Unknown, layout.ReadConsole("cli").Queue.Single(e => e.RequestId == "r2").State);
        Assert.False(layout.MoveConsoleCommand("cli", "r2", ConsoleQueueStates.Dispatching, ConsoleQueueStates.Started, "x2", null).Moved);
        Assert.True(layout.MoveConsoleCommand("cli", "r2", ConsoleQueueStates.Unknown, ConsoleQueueStates.Cancelled, null, "dismissed").Moved);
    }

    [Fact]
    public void TheCliCannotBeMovedToAnotherDesktop_OtherShellsCan()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("extra", d));
        var other = layout.CreateDesktop("Other");
        Assert.Equal("cli-not-movable", Assert.Throws<ConsoleOpException>(() => layout.MoveProcess("cli", other)).Reason);
        Assert.Equal(d, layout.MoveProcess("extra", other));
    }

    // -- Moves ---------------------------------------------------------------------------------------

    [Fact]
    public void Moves_AreRecorded_Ended_AndOnlyEndedOnesAgeOut()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        var now = DateTime.UtcNow;
        layout.RecordConsoleMove(new ConsoleMove("p:live", "cli", "x1", "local", 4, "claude",
            new ConsoleMovePlace(d, "pane-right"), null, null, null, now, now));
        for (var i = 0; i < SessionStore.MaxEndedMovesPerConsole + 5; i++)
        {
            layout.RecordConsoleMove(new ConsoleMove($"p:{i}", "cli", null, null, null, null, new ConsoleMovePlace(null, "dock"), null, null, null, now, now));
            layout.EndConsoleMove($"p:{i}", "exited");
        }

        var moves = layout.ReadConsole("cli").Moves;
        Assert.Contains(moves, m => m.DaemonProcessId == "p:live" && m.EndedAt is null && m.Place.Kind == "pane-right");
        Assert.Equal(SessionStore.MaxEndedMovesPerConsole, moves.Count(m => m.EndedAt is not null));
        Assert.True(layout.ForgetConsoleMove("p:live"));
    }

    [Fact]
    public void ShuttingDownTheDesktop_ForgetsItsConsoleRows()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AcceptConsoleCommand("cli", "local", "r1", "local", "ls", ConsolePlaces.Inline);
        var other = layout.CreateDesktop("Other");
        layout.ShutdownDesktop(d);
        Assert.Empty(store.ReadConsoleQueue("cli"));
        Assert.NotNull(other);
    }

    // -- The shared op table -------------------------------------------------------------------------

    [Fact]
    public void ConsoleOps_ParseBoundAndAnswer()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        var add = ConsoleOps.Invoke(layout, ConsoleOps.AddMachineShell, JsonDocument.Parse("""
            {"consoleId":"cli","homeHostKey":"local","hostKey":"u@b:22","process":{"id":"sb","name":"b","sourceUri":"workspace://u@b"}}
            """).RootElement);
        Assert.Equal(d, add.DesktopId);
        Assert.True(add.ChangedRows);

        var accept = ConsoleOps.Invoke(layout, ConsoleOps.Accept, JsonDocument.Parse("""
            {"consoleId":"cli","homeHostKey":"local","acceptId":"a1","hostKey":"u@b:22","command":"uname -a","correlationId":"ignored"}
            """).RootElement);
        Assert.False(accept.ChangedRows);
        var json = JsonSerializer.SerializeToElement(accept.Result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(1, json.GetProperty("entry").GetProperty("seq").GetInt64());

        Assert.Equal("invalid", Assert.Throws<ConsoleOpException>(() => ConsoleOps.Invoke(layout, ConsoleOps.Accept,
            JsonDocument.Parse("""{"consoleId":"cli","homeHostKey":"local","acceptId":"a\u0001","hostKey":"local","command":"x"}""").RootElement)).Reason);
        Assert.Equal("invalid-command", Assert.Throws<ConsoleOpException>(() => ConsoleOps.Invoke(layout, ConsoleOps.Accept,
            JsonDocument.Parse("""{"consoleId":"cli","homeHostKey":"local","acceptId":"a2","hostKey":"local","command":""}""").RootElement)).Reason);
    }
}
