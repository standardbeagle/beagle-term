using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// Every graceful stop records what it cuts off in the shutdown ledger BEFORE it stops — not only an
/// announced replace. An installer's <c>--stop-local</c> sends a plain <c>server.shutdown</c> and kills
/// the daemon soon after its answer (a fixed patience), so the record must exist by the time the
/// reply is written: a tablet's install left no ledger at all, and nothing was restarted after it.
/// And a daemon that ends any other way (SIGTERM, idle shutdown — its dispose) records it too.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ShutdownRecordsLedgerTests
{
    private static void SkipUnlessUnixShell() =>
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerShutdown_RecordsTheLedger_BeforeItAnswers(bool immediately)
    {
        SkipUnlessUnixShell();
        var server = Daemon.CreateIsolatedForTests();
        var stopRequested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.EnableRemoteShutdown(reason => stopRequested.TrySetResult(reason));
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var processId = await SpawnBashAsync(client);

            var reply = await client.RequestAsync("server.shutdown",
                new { reason = "--stop-local", immediately, graceSeconds = 30 });
            Assert.False(reply.TryGetProperty("error", out var error), $"server.shutdown: {error}");
            Assert.True(reply.GetProperty("result").GetProperty("stopping").GetBoolean());

            // By the time the caller has its answer — the moment an installer may kill the process.
            Assert.NotNull(NextDaemonsView(server.IsolatedStateRootForTests!).Peek(processId));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ADaemonThatEndsWithoutServerShutdown_StillRecordsTheLedger()
    {
        SkipUnlessUnixShell();
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        try
        {
            string processId;
            await using (var client = await DaemonWireClient.ConnectAsync(server))
                processId = await SpawnBashAsync(client);

            await server.DisposeAsync();

            Assert.NotNull(NextDaemonsView(root).Peek(processId));
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    /// <summary>
    /// A SIGTERM records the ledger in its handler, before any teardown: a sender that follows TERM with KILL, or a
    /// supervisor's short grace, leaves dispose no time. On an SSH host a SIGTERM from outside ended the daemon with
    /// nothing written after it, and the inline claude it cut off was never brought back. The teardown leaves the file alone:
    /// after a long save the next server has read it, and it is its own by then.
    /// </summary>
    [SkippableFact]
    public async Task ATerminationSignal_RecordsTheLedger_BeforeAnyTeardown_AndOnlyThen()
    {
        SkipUnlessUnixShell();
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var processId = await SpawnBashAsync(client);

            server.RecordAndSaveOnSignal();

            // Nothing disposed: the record is there although the daemon could be killed this instant.
            Assert.NotNull(NextDaemonsView(root).Peek(processId));

            var ledger = Path.Combine(root, ShutdownLedger.FileName);
            Assert.True(File.Exists(ledger), $"{ledger} was not written");
            File.Delete(ledger);
            await SpawnBashAsync(client); // not in the record yet: with only what is known, a second record would write nothing
            await server.DisposeAsync();
            Assert.False(File.Exists(ledger), $"{ledger} was written again");
        }
        finally
        {
            await server.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    /// <summary>
    /// The record keeps where the terminal's work WAS, and a restart that names it (<c>continueOf</c>) starts there — not
    /// where the window recorded it starting. A shell that had <c>cd</c>'d into a project came back in its start
    /// directory after an upgrade, so the <c>claude --continue</c> typed back into it resumed another directory's
    /// conversation, or none.
    /// </summary>
    [SkippableFact]
    public async Task TheRecord_KeepsWhereTheShellWas_AndItsRestartStartsThere()
    {
        SkipUnlessUnixShell();
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        var moved = Directory.CreateDirectory(Path.Combine(root, "work", "project")).FullName;
        Daemon? next = null;
        try
        {
            string processId;
            await using (var client = await DaemonWireClient.ConnectAsync(server))
            {
                processId = await SpawnBashAsync(client);
                var line = System.Text.Encoding.UTF8.GetBytes($"cd '{moved}'\n");
                var input = await client.RequestAsync("process.input", new { processId, data = Convert.ToBase64String(line) });
                Assert.False(input.TryGetProperty("error", out var e), $"process.input: {e}");
                var processes = server.ProcessHandlerForTests;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!(processes.TryGetLiveProcess(processId, out var m) && m.LiveCwd() == moved))
                {
                    if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException("the shell never reached the project directory");
                    await Task.Delay(100);
                }
            }

            await server.DisposeAsync();
            Assert.Equal(moved, NextDaemonsView(root).Peek(processId)?.Cwd);

            // The next daemon, over the same state root: a restart naming the record starts in it, whatever the window sends.
            next = Daemon.CreateSuccessorForTests(server);
            // In-process both daemons share the static instance id, and a daemon never acts on its own records.
            next.ProcessHandlerForTests.Ledger = NextDaemonsView(root);
            await using var after = await DaemonWireClient.ConnectAsync(next);
            var sm = await after.RequestAsync("sm.connect", new { connectionKind = "local" });
            var smId = sm.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
            var restart = await after.RequestAsync("process.spawn", new
            {
                sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24,
                cwd = root, continueOf = processId,
            });
            Assert.False(restart.TryGetProperty("error", out var e3), $"process.spawn: {e3}");
            Assert.Equal(moved, restart.GetProperty("result").GetProperty("cwd").GetString());
            await after.RequestAsync("process.kill", new { processId = restart.GetProperty("result").GetProperty("processId").GetString() });
        }
        finally
        {
            await server.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    /// <summary>
    /// An update ends a plain shell. The one opened in its place starts in its folder, under its old lines, and names its last
    /// command without running it: the command adds a line to a file, and that file has one line to the end. A real shell on both
    /// servers. SIMULATED: both servers are in this process, and the test's folder is called memory for the key.
    /// </summary>
    [SkippableTheory]
    [InlineData("update")]
    [InlineData("stop")]
    [InlineData("signal")]
    public async Task AShellAnUpdateEnds_ComesBackWithItsText_InItsFolder_AndItsLastCommandIsOnlyShown(string how)
    {
        SkipUnlessUnixShell();
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "work", "project")).FullName;
        var ran = Path.Combine(folder, "ran.txt");
        var runtime = Directory.CreateDirectory(Path.Combine(root, "runtime")).FullName;
        var dir = Path.Combine(root, "test-screens");
        RestartScreens Screens() => new(dir, Path.Combine(root, "test-screens.json"), new MemoryKeyProtector(runtime, _ => true),
            () => BeagleTerm.Utilities.PolicyAnswer.None);
        const string command = "echo once >> ran.txt; echo what-it-printed";
        Daemon? next = null;
        try
        {
            server.SetRestartScreens(Screens());
            server.EnableRemoteShutdown(_ => { });
            server.OnlyWhenSomethingChangesForTests();
            string id;
            await using (var client = await DaemonWireClient.ConnectAsync(server))
            {
                id = await SpawnBashAsync(client);
                await TypeAsync(client, id, $"cd '{folder}'\n");
                await TypeAsync(client, id, command + "\n");
                await UntilAsync(() => ScreenOf(server, id).Split('\n').Any(l => l.TrimEnd() == "what-it-printed"));
                if (how == "signal") server.RecordAndSaveOnSignal();
                else
                {
                    var told = how == "stop" ? await client.RequestAsync("server.shutdown", new { reason = "a stop", immediately = true })
                        : await client.RequestAsync("server.announceShutdown", new { action = "replace", reason = "an update", immediately = true });
                    Assert.False(told.TryGetProperty("error", out var e), $"{how}: {e}");
                }
                // A stop saves them after its answer. An update has by then: whoever replaces this server may end it on that.
                if (how == "stop") await UntilAsync(() => Screens().Read(id) is not null);
                Assert.Equal(command, Screens().Read(id)?.Command);
                foreach (var file in Directory.GetFiles(dir))
                    Assert.DoesNotContain("what-it-printed", System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file)), StringComparison.Ordinal);
            }
            await server.DisposeAsync();

            next = Daemon.CreateSuccessorForTests(server);
            // In-process both daemons share the static instance id, and a daemon never acts on its own records.
            next.ProcessHandlerForTests.Ledger = NextDaemonsView(root);
            next.SetRestartScreens(Screens());
            await using var after = await DaemonWireClient.ConnectAsync(next);
            var smId = (await after.RequestAsync("sm.connect", new { connectionKind = "local" })).GetProperty("result").GetProperty("sessionManagerId").GetString()!;
            var reply = await after.RequestAsync("process.spawn", new
            {
                sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24, cwd = root, continueOf = id,
            });
            Assert.False(reply.TryGetProperty("error", out var e2), $"process.spawn: {e2}");
            var back = reply.GetProperty("result").GetProperty("processId").GetString()!;
            Assert.Equal(folder, reply.GetProperty("result").GetProperty("cwd").GetString());

            // The new shell answers, so whatever had been typed into it before this would have run by now.
            await TypeAsync(after, back, "pwd > where.txt\n");
            await UntilAsync(() => File.Exists(Path.Combine(folder, "where.txt")) && File.ReadAllText(Path.Combine(folder, "where.txt")).EndsWith('\n'));
            Assert.Equal(folder, (await File.ReadAllTextAsync(Path.Combine(folder, "where.txt"))).TrimEnd());
            Assert.Equal(["once"], await File.ReadAllLinesAsync(ran));

            // The file can be there before the server has read what the terminal showed of the command.
            await UntilAsync(() => ScreenOf(next, back).Contains("pwd > where.txt", StringComparison.Ordinal));
            var shown = ScreenOf(next, back);
            int At(string text) => shown.IndexOf(text, StringComparison.Ordinal);
            Assert.True(At("what-it-printed") >= 0, shown);
            Assert.True(At($"Reopened after {(how == "update" ? "an update" : "a stop")} of BeagleTerm at ") > At("what-it-printed"), shown);
            Assert.True(At("Last command, not run again: " + command) > At("Reopened after"), shown);
            Assert.True(At("pwd > where.txt") > At("Last command"), shown);
            await after.RequestAsync("process.kill", new { processId = back });
        }
        finally
        {
            await server.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    private static string ScreenOf(Daemon server, string id) =>
        server.ProcessHandlerForTests.TryGetLiveProcess(id, out var p) && p.Pump.TryPastRows(500) is { } past
            ? System.Text.RegularExpressions.Regex.Replace(past.Rows, "\u001b\\[[0-9;:]*m", "") : "";

    private static async Task TypeAsync(DaemonWireClient client, string processId, string text)
    {
        var reply = await client.RequestAsync("process.input", new { processId, data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) });
        Assert.False(reply.TryGetProperty("error", out var e), $"process.input: {e}");
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException("it never came to that");
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// A program that is no window and runs another command may not go on as a cut-off terminal. It starts as itself, and the
    /// window's Run again then starts the terminal's own command instead of being given that program.
    /// </summary>
    [SkippableFact]
    public async Task ARefusedClient_DoesNotStandInTheWayOfRunAgain()
    {
        SkipUnlessUnixShell();
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            new ShutdownLedger(Path.Combine(server.IsolatedStateRootForTests!, ShutdownLedger.FileName), "old").Record(ShutdownPlanner.ActionStop,
                [new LedgerTerminal("p-lost", "working", null, "make")]);
            var ledger = server.ProcessHandlerForTests.Ledger = NextDaemonsView(server.IsolatedStateRootForTests!);
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var smId = (await client.RequestAsync("sm.connect", new { connectionKind = "local" })).GetProperty("result").GetProperty("sessionManagerId").GetString()!;
            async Task<string> StartAsync(bool window)
            {
                var reply = await client.RequestAsync("process.spawn", new
                {
                    sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24, continueOf = "p-lost", window,
                });
                Assert.False(reply.TryGetProperty("error", out var e), $"process.spawn: {e}");
                return reply.GetProperty("result").GetProperty("processId").GetString()!;
            }

            var other = await StartAsync(window: false);
            Assert.NotNull(ledger.Peek("p-lost"));
            var again = await StartAsync(window: true);
            Assert.NotEqual(other, again);
            Assert.Null(ledger.Peek("p-lost"));
            foreach (var id in new[] { other, again }) await client.RequestAsync("process.kill", new { processId = id });
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>The ledger as the NEXT daemon reads it (records cut by another instance than its own).</summary>
    private static ShutdownLedger NextDaemonsView(string root) =>
        new(Path.Combine(root, ShutdownLedger.FileName), instanceId: "the-next-daemon");

    private static async Task<string> SpawnBashAsync(DaemonWireClient client)
    {
        var sm = await client.RequestAsync("sm.connect", new { connectionKind = "local" });
        Assert.False(sm.TryGetProperty("error", out var e1), $"sm.connect: {e1}");
        var smId = sm.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var spawn = await client.RequestAsync("process.spawn",
            new { sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24 });
        Assert.False(spawn.TryGetProperty("error", out var e2), $"process.spawn: {e2}");
        return spawn.GetProperty("result").GetProperty("processId").GetString()!;
    }
}
