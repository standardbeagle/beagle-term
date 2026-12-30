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
    public void Migration_SeveralConsoles_FirstInProcessOrderIsTheCli_OthersAreItsHiddenShells_NothingDeleted()
    {
        using var fixture = V21With(("b", "powershell", 1), ("a", "powershell", 0), ("c", "powershell", 2), ("t", "pty", 3));
        var store = fixture.OpenStore();
        var layout = new LayoutService(store);

        Assert.Equal(CliRoles.Cli, RoleOf(layout, "d1", "a"));
        Assert.Equal(CliRoles.MachineShell, RoleOf(layout, "d1", "b"));
        Assert.Equal(CliRoles.MachineShell, RoleOf(layout, "d1", "c"));
        Assert.Equal("a", store.GetDesktopProcess("b")!.ConsoleOf);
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
        Assert.Equal(CliRoles.MachineShell, RoleOf(again, "d1", "b"));
    }

    [Fact]
    public void TwoMarkedRows_TheEarlierKeepsIt_TheOtherIsItsShell_AndIsKept()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("a", d));
        // An older build's cross-host move brought a second CLI here.
        store.UpsertDesktopProcess(Proc("b", d) with { IsCli = true });

        var fresh = new LayoutService(store);
        Assert.Equal(CliRoles.Cli, RoleOf(fresh, d, "a"));
        Assert.Equal(CliRoles.MachineShell, RoleOf(fresh, d, "b"));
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

    // -- One command window per desktop: every other shell is carried into it --------------------------

    private static ConsoleSettings Console(SessionStore store, string id) => store.GetDesktopProcess(id)!.Console!;

    private static int Clis(LayoutService layout, string desktop) =>
        Desktop(layout, desktop).Processes.Count(p => p.Type == CliRoles.ConsoleType && p.Role != CliRoles.MachineShell);

    [Fact]
    public void AStoredShellOnAnotherMachine_BecomesThatMachineOfTheCli_WithItsSessionAndTheTargetUnchanged()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        store.UpsertDesktopProcess(Proc("site", d, uri: "workspace://u@site") with { SourceKind = "ssh", SessionKey = "sm-7", Cwd = "/srv", IsForeground = true });

        var loaded = new LayoutService(store);
        Assert.Equal(CliRoles.MachineShell, RoleOf(loaded, d, "site"));
        Assert.Equal("cli", Desktop(loaded, d).ForegroundProcessId);
        var row = store.GetDesktopProcess("site")!;
        Assert.Equal(("cli", "sm-7", "/srv"), (row.ConsoleOf, row.SessionKey, row.Cwd));
        var host = Console(store, "cli").Hosts.Single(h => h.ProcessId == "site");
        Assert.Equal(("u@site", 2, false), (host.HostKey, host.Number, host.Closed));
        Assert.Equal("local", Console(store, "cli").Target);
        Assert.Equal(1, Clis(loaded, d));
    }

    /// <summary>The window's rule (<c>connectionKeyFromUri</c>): a scheme in capitals names the same machine.</summary>
    [Theory]
    [InlineData("workspace://u@b3", "u@b3")]
    [InlineData("WORKSPACE://u@b3", "u@b3")]
    [InlineData("WSL://Ubuntu", "Ubuntu")]
    [InlineData("Wsl://", "default")]
    public void AShellsMachine_IsKeyedWithoutItsScheme_InAnyCase(string uri, string key) =>
        Assert.Equal(key, CliRoles.HostKeyOf(Proc("p", "d", uri: uri)));

    [Fact]
    public void AStoredShellOnAMachineTheCliHas_IsKeptAsASpare_NeverDeleted_AndNeverTakesItsPlace()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@site:22", Proc("main", d));
        store.UpsertDesktopProcess(Proc("home2", d));
        store.UpsertDesktopProcess(Proc("site2", d, uri: "workspace://u@site") with { SourceKind = "ssh" });

        var loaded = new LayoutService(store);
        Assert.Equal(CliRoles.MachineShell, RoleOf(loaded, d, "home2"));
        Assert.Equal(CliRoles.MachineShell, RoleOf(loaded, d, "site2"));
        var settings = Console(store, "cli");
        Assert.True(settings.Hosts.Single(h => h.ProcessId == "home2").Closed);
        Assert.True(settings.Hosts.Single(h => h.ProcessId == "site2").Closed);
        Assert.Equal("main", settings.Open("u@site")!.ProcessId);
        Assert.Null(settings.Open("local")!.ProcessId);
        // Loading again carries nothing twice.
        var before = settings.ToJson();
        new LayoutService(store).ListDesktops();
        Assert.Equal(before, Console(store, "cli").ToJson());
    }

    [Fact]
    public void ACarryOver_NeverStopsAtTheMachineLimit()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        for (var i = 0; i < ConsoleSettings.MaxHosts + 3; i++)
            store.UpsertDesktopProcess(Proc($"s{i}", d, uri: $"workspace://u@h{i}") with { SourceKind = "ssh" });
        var loaded = new LayoutService(store);
        Assert.Equal(1, Clis(loaded, d));
        Assert.Equal(ConsoleSettings.MaxHosts + 4, Console(store, "cli").Hosts.Count);
    }

    [Fact]
    public void ASecondCli_BringsItsQueueItsMovesAndItsMachines()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AcceptConsoleCommand("cli", "local", "mine", "local", "ls", ConsolePlaces.Inline);
        var other = layout.CreateDesktop("Other");
        layout.AddProcess(other, Proc("second", other, uri: "workspace://u@site") with { SourceKind = "ssh" });
        layout.EnsureConsole("second", "u@site:22", ConsoleSettings.Pwsh);
        layout.AddMachineShell("second", "u@site:22", "u@b3:22", Proc("b3", other));
        layout.AcceptConsoleCommand("second", "u@site:22", "r1", "u@site:22", "make", ConsolePlaces.Inline);
        layout.AcceptConsoleCommand("second", "u@site:22", "r2", "u@b3:22", "make test", ConsolePlaces.Inline);
        var now = DateTime.UtcNow;
        layout.RecordConsoleMove(new ConsoleMove("p:1", "second", "x1", "u@b3:22", 1, "top", new ConsoleMovePlace(other, "dock"), null, null, null, now, now));
        // What an older build could leave: both marked, on one desktop.
        foreach (var id in new[] { "second", "b3" })
            store.UpsertDesktopProcess(store.GetDesktopProcess(id)! with { DesktopId = d });

        var loaded = new LayoutService(store);
        Assert.Equal(1, Clis(loaded, d));
        Assert.Equal("cli", store.GetDesktopProcess("b3")!.ConsoleOf);
        var (_, queue, moves) = loaded.ReadConsole("cli");
        Assert.Equal(["mine", "r1", "r2"], queue.Select(q => q.RequestId));
        Assert.Equal([1L, 2L, 3L], queue.Select(q => q.Seq));
        Assert.All(queue, q => Assert.NotNull(Console(store, "cli").Open(q.HostKey)));
        Assert.All(queue, q => Assert.Equal(ConsoleQueueStates.Waiting, q.State));
        Assert.Equal("p:1", Assert.Single(moves).DaemonProcessId);
        Assert.Empty(store.ReadConsoleQueue("second"));
        Assert.Equal(4, loaded.AcceptConsoleCommand("cli", "local", "r3", "local", "pwd", ConsolePlaces.Inline).Entry.Seq);
    }

    [Fact]
    public void AShellAddedToADesktopThatHasACli_JoinsIt()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("tab", d) with { IsForeground = true });
        layout.AddProcess(d, Proc("wsl", d, uri: "wsl://") with { SourceKind = "wsl" });

        Assert.Equal(1, Clis(layout, d));
        Assert.Equal("cli", Desktop(layout, d).ForegroundProcessId);
        Assert.True(Console(store, "cli").Hosts.Single(h => h.ProcessId == "tab").Closed);
        Assert.Equal("default", Console(store, "cli").Hosts.Single(h => h.ProcessId == "wsl").HostKey);
        // An older window that still draws it as a tab puts it in front: the console is what is in front.
        layout.SetForeground(d, "tab");
        Assert.Equal("cli", Desktop(layout, d).ForegroundProcessId);
        // A re-add (a rename) changes no number.
        layout.AddProcess(d, Proc("wsl", d, uri: "wsl://") with { SourceKind = "wsl", Name = "renamed" });
        Assert.Equal(3, Console(store, "cli").Hosts.Count);
    }

    [Fact]
    public void MachineShellsLeftByARemovedCli_JoinTheNextOne()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@b3:22", Proc("b3", d, uri: "workspace://u@b3") with { SourceKind = "ssh" });
        layout.RemoveProcess("cli");
        Assert.True(Desktop(layout, d).NeedsCli);

        layout.AddProcess(d, Proc("next", d));
        Assert.Equal(CliRoles.Cli, RoleOf(layout, d, "next"));
        Assert.Equal("next", store.GetDesktopProcess("b3")!.ConsoleOf);
        Assert.False(Console(store, "next").Hosts.Single(h => h.ProcessId == "b3").Closed);
    }

    [Fact]
    public void RemovingAMachineShellsRow_ClosesItsMachine()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@b3:22", Proc("b3", d));
        layout.AcceptConsoleCommand("cli", "local", "r1", "u@b3:22", "make", ConsolePlaces.Inline);
        // An older window closes the tab it still draws for it.
        layout.RemoveProcess("b3");
        Assert.Null(Console(store, "cli").Open("u@b3:22"));
        Assert.Equal("local", Console(store, "cli").Target);
        Assert.Equal(ConsoleQueueStates.Cancelled, layout.ReadConsole("cli").Queue.Single().State);
    }

    [Fact]
    public void TheOldShellChoice_IsTakenOnce_FromAWindowThatStillHoldsIt()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("tab", d));
        Assert.Null(Console(store, "cli").Shell);
        Assert.Equal(ConsoleSettings.Pwsh, layout.EnsureConsole("cli", "local", ConsoleSettings.Pwsh).Settings.Shell);
        Assert.Equal(ConsoleSettings.Pwsh, layout.EnsureConsole("cli", "local", ConsoleSettings.PsBash).Settings.Shell);
    }

    [Fact]
    public void WithNoOldChoice_TheShellIsPsBash()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("tab", d));
        Assert.Equal(ConsoleSettings.PsBash, layout.EnsureConsole("cli", "local").Settings.Shell);
    }

    [Fact]
    public void ASpare_IsForgottenOnlyWhenAskedByName_AndAMachinesOwnShellNeverIs()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@b3:22", Proc("b3", d));
        layout.AddProcess(d, Proc("spare", d));

        Assert.Equal("not-spare", Assert.Throws<ConsoleOpException>(() => layout.ForgetSpareShell("cli", "b3")).Reason);
        Assert.Equal("not-spare", Assert.Throws<ConsoleOpException>(() => layout.ForgetSpareShell("cli", "cli")).Reason);
        Assert.Equal("spare", layout.ForgetSpareShell("cli", "spare").Removed!.Id);
        Assert.Null(store.GetDesktopProcess("spare"));
        Assert.DoesNotContain(Console(store, "cli").Hosts, h => h.ProcessId == "spare");
        // Asked again (another window, a retry): nothing left to do.
        Assert.Null(layout.ForgetSpareShell("cli", "spare").Removed);
    }

    [Fact]
    public void FoldIntoCli_StaysAnsweredForOlderWindows()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddProcess(d, Proc("same", d));
        layout.AddProcess(d, Proc("other", d, uri: "workspace://u@site") with { SourceKind = "ssh" });

        Assert.Equal("machine-taken", Assert.Throws<ConsoleOpException>(() => layout.FoldIntoCli("same", "local", "local")).Reason);
        Assert.Equal("other", layout.FoldIntoCli("other", "local", "u@site:22").Host.ProcessId);
        Assert.Equal("not-extra-shell", Assert.Throws<ConsoleOpException>(() => layout.FoldIntoCli("cli", "local", "local")).Reason);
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
    public void NoShellOfAConsoleMovesToAnotherDesktop_HoweverItIsAsked()
    {
        var (store, layout, d) = Fresh();
        using var _ = store;
        layout.AddProcess(d, Proc("cli", d));
        layout.AddMachineShell("cli", "local", "u@b3:22", Proc("b3", d));
        var other = layout.CreateDesktop("Other");
        foreach (var (id, reason) in new[] { ("cli", "cli-not-movable"), ("b3", "machine-shell-not-movable") })
        {
            Assert.Equal(reason, Assert.Throws<ConsoleOpException>(() => layout.MoveProcess(id, other)).Reason);
            Assert.Equal(reason, Assert.Throws<ConsoleOpException>(() => layout.AddProcess(other, Proc(id, other))).Reason);
            Assert.Equal(d, store.GetDesktopProcess(id)!.DesktopId);
        }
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
