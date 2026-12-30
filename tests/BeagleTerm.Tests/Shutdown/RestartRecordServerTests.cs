using System.Diagnostics;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>
/// The restart record of a real server with real shells. The restart of the computer is SIMULATED: the file as it was while the
/// shell ran, read under another boot identity, with no ledger beside it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RestartRecordServerTests
{
    private static readonly BootIdentity AnotherStart = new("another-start-of-this-computer", BootIdentity.Current.Session, DateTimeOffset.UnixEpoch);

    [SkippableFact]
    public async Task AShellsFolderAndProgram_AreOnDiskWhileNothingIsWrong_AndItsRestartOpensThere()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "reads the program in front from /proc");
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        var moved = Directory.CreateDirectory(Path.Combine(root, "work", "project")).FullName;
        var after = Path.Combine(root, "after-the-restart.json");
        Daemon? next = null;
        try
        {
            string processId;
            await using (var client = await DaemonWireClient.ConnectAsync(server))
            {
                processId = await SpawnBashAsync(client, root);
                await TypeAsync(client, processId, $"cd '{moved}'; sleep 300\n");
                await UntilAsync(() =>
                {
                    server.WriteRestartRecord();
                    return Read(Path.Combine(root, RestartRecord.FileName)).Peek(processId) is { Entry: var e } && e.Folder == moved && e.Running?.Argv is ["sleep", "300"];
                });
                File.Copy(Path.Combine(root, RestartRecord.FileName), after);
            }
            var lost = Read(after).Peek(processId)!;
            Assert.Equal(LossCauses.Machine, lost.Cause);
            Assert.True(lost.Entry.Shell);
            Assert.Equal(root, lost.Entry.StartedIn);
            await server.DisposeAsync();

            next = Daemon.CreateSuccessorForTests(server);
            next.ProcessHandlerForTests.Ledger = null;
            next.ProcessHandlerForTests.RestartRecord = Read(after);
            await using var window = await DaemonWireClient.ConnectAsync(next);
            // It names no folder: the record knows it. One it names after a restart of the computer is the user's choice.
            var (id, cwd) = await SpawnAsync(window, null, processId);
            Assert.Equal(moved, cwd);
            Assert.Null(Read(after).Peek(processId));
            // The program is a fact, not an act: a shell opened, and nothing was typed into it.
            await window.RequestAsync("process.kill", new { processId = id });
        }
        finally
        {
            await server.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }

    [SkippableFact]
    public async Task ATerminalTheUserCloses_IsGoneFromTheRecordAtOnce()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var path = Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var closed = await SpawnBashAsync(client, null);
        var kept = await SpawnBashAsync(client, null);
        await UntilAsync(() =>
        {
            server.WriteRestartRecord();
            return Read(path).Peek(closed) is not null && Read(path).Peek(kept) is not null;
        });

        await client.RequestAsync("process.kill", new { processId = closed });

        await UntilAsync(() => !File.ReadAllText(path).Contains(closed, StringComparison.Ordinal));
        server.WriteRestartRecord();
        Assert.DoesNotContain(closed, await File.ReadAllTextAsync(path));
        Assert.NotNull(Read(path).Peek(kept));
    }

    /// <summary>Nobody asks for a pass here: the server's own timer and the changes it hears of write the file.</summary>
    [SkippableFact]
    public async Task OpeningATerminal_AndMovingItToAnotherFolder_WriteTheRecordByThemselves()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var path = Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName);
        var moved = Directory.CreateDirectory(Path.Combine(server.IsolatedStateRootForTests!, "moved")).FullName;
        await using var client = await DaemonWireClient.ConnectAsync(server);
        await server.StartLocalAsync();
        server.OnlyWhenSomethingChangesForTests();

        var id = await SpawnBashAsync(client, server.IsolatedStateRootForTests);
        await UntilAsync(() => Read(path).Peek(id) is not null);
        // The shell says where it is (OSC 7), as an interactive one does at each prompt.
        await TypeAsync(client, id, $"cd '{moved}'; printf '\\033]7;file://%s\\007' \"$PWD\"\n");
        await UntilAsync(() => Read(path).Peek(id)?.Entry.Folder == moved);
    }

    /// <summary>The real exit: the terminal has ended by the time it is said that the user closed it.</summary>
    [SkippableFact]
    public async Task ATerminalClosedWhileAPassReads_IsNotWrittenByIt()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        server.OnlyWhenSomethingChangesForTests();
        var path = Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var closed = await SpawnBashAsync(client, null);
        var kept = await SpawnBashAsync(client, null);
        await UntilAsync(() =>
        {
            server.WriteRestartRecord();
            return Read(path).Peek(closed) is not null && Read(path).Peek(kept) is not null;
        });

        using var hasRead = new ManualResetEventSlim();
        using var mayWrite = new ManualResetEventSlim();
        server.RestartRecordReadForTests = () =>
        {
            hasRead.Set();
            mayWrite.Wait(TestTimeouts.Hang);
        };
        var pass = Task.Run(server.WriteRestartRecord);
        Assert.True(hasRead.Wait(TestTimeouts.Hang));
        await client.RequestAsync("process.kill", new { processId = closed });
        await UntilAsync(() => !File.ReadAllText(path).Contains(closed, StringComparison.Ordinal));
        server.RestartRecordReadForTests = null;
        mayWrite.Set();
        await pass.WaitAsync(TestTimeouts.Hang);

        Assert.DoesNotContain(closed, await File.ReadAllTextAsync(path));
        Assert.NotNull(Read(path).Peek(kept));
    }

    /// <summary>
    /// A shell opened in place of a lost one starts under its old lines, none of which reach it, and closing it leaves nothing
    /// (SIMULATED: a record and a file of another start of the computer; the key's protection is a stand-in).
    /// </summary>
    [SkippableFact]
    public async Task AReopenedShell_StandsUnderItsOldLines_UntilTheUserClosesIt()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var dir = Path.Combine(server.IsolatedStateRootForTests!, "test-screens");
        RestartScreens Screens() => new(dir, Path.Combine(server.IsolatedStateRootForTests!, "test-screens.json"), new UnprotectedTestKey(),
            () => BeagleTerm.Utilities.PolicyAnswer.None);
        var before = Screens();
        before.Begin();
        before.Save("p-lost", "touch typed-by-old-lines\nold line", 1);
        File.SetLastWriteTimeUtc(before.PathOf("p-lost"), DateTime.UtcNow.AddHours(-1));
        var screens = Screens();
        server.SetRestartScreens(screens);
        LoseAShell(server, "p-lost");
        await using var client = await DaemonWireClient.ConnectAsync(server);

        var (id, _) = await SpawnAsync(client, null, "p-lost");
        await UntilAsync(() =>
        {
            server.WriteRestartRecord();
            return Screens().Load(id) is not null && !File.Exists(before.PathOf("p-lost"));
        });
        var saved = Screens().Load(id)!;
        Assert.InRange(saved.IndexOf("Reopened after a restart at", StringComparison.Ordinal), saved.IndexOf("old line", StringComparison.Ordinal), saved.Length);

        await TypeAsync(client, id, "touch typed-by-the-test\n");
        await UntilAsync(() => File.Exists(Path.Combine(server.IsolatedStateRootForTests!, "typed-by-the-test")));
        Assert.False(File.Exists(Path.Combine(server.IsolatedStateRootForTests!, "typed-by-old-lines")));

        await client.RequestAsync("process.kill", new { processId = id });
        await UntilAsync(() => Directory.GetFiles(dir, "*" + RestartScreens.Extension).Length == 0);
    }

    /// <summary>Saving the screens can take long: the record does not wait for them.</summary>
    [SkippableFact]
    public async Task APass_WritesTheRecordBeforeTheScreens()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var path = Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName);
        bool? recorded = null;
        var screens = new RestartScreens(Path.Combine(server.IsolatedStateRootForTests!, "test-screens"), Path.Combine(server.IsolatedStateRootForTests!, "test-screens.json"),
            new UnprotectedTestKey { BeforeCreating = () => recorded ??= File.Exists(path) }, () => BeagleTerm.Utilities.PolicyAnswer.None);
        server.SetRestartScreens(screens);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var id = await SpawnBashAsync(client, null);
        await TypeAsync(client, id, "echo something\n");
        await UntilAsync(() =>
        {
            server.WriteRestartRecord();
            return screens.Has(id) && File.Exists(screens.PathOf(id));
        });
        Assert.True(recorded);
    }

    /// <summary>
    /// Whoever deploys by itself asks this before it ends a shell: what the shell shows is on disk, or the answer says that it is not,
    /// also when the disk does not come back (SIMULATED: the key's file), and a stop goes on then. A key that went after the text was
    /// saved leaves a file nobody can open.
    /// </summary>
    [SkippableTheory]
    [InlineData("saved")]
    [InlineData("off")]
    [InlineData("no-key")]
    [InlineData("key-gone")]
    [InlineData("stuck")]
    public async Task BeforeAnUpdate_TheServerSavesFirst_AndSaysPerShellWhetherItsTextIsSaved(string how)
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        using var stuck = new ManualResetEventSlim(how != "stuck");
        await using var server = Daemon.CreateIsolatedForTests();
        server.OnlyWhenSomethingChangesForTests();
        if (how == "stuck") server.ScreensBeforeUpdateForTests = TimeSpan.FromMilliseconds(300);
        RestartScreens Screens(UnprotectedTestKey key) => new(Path.Combine(server.IsolatedStateRootForTests!, "test-screens"),
            Path.Combine(server.IsolatedStateRootForTests!, "test-screens.json"), key, () => BeagleTerm.Utilities.PolicyAnswer.None);
        var key = new UnprotectedTestKey { Fails = how == "no-key", BeforeCreating = stuck.Wait };
        var screens = Screens(key);
        if (how == "off") Assert.True(screens.Set(false));
        server.SetRestartScreens(screens);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var id = await SpawnBashAsync(client, null);
        await TypeAsync(client, id, "echo it-$((40+2))\n");
        await UntilAsync(() => server.ProcessHandlerForTests.TryGetLiveProcess(id, out var p) && p.Pump.TryPastRows(100)?.Rows.Contains("it-42") == true);

        try
        {
            if (how == "key-gone")
            {
                Assert.True(await TextSavedAsync());
                key.Fails = true;
            }
            Assert.Equal(how == "saved", await TextSavedAsync());
            // Not asked to save, it says nothing of it.
            var plain = (await client.RequestAsync("server.shutdownPreview")).GetProperty("result").GetProperty("items")[0];
            Assert.False(plain.TryGetProperty("textSaved", out _));
            if (how == "stuck") await Task.Run(server.RecordAndSaveOnSignal).WaitAsync(TestTimeouts.Hang);
        }
        finally { stuck.Set(); }
        if (how == "saved") Assert.Contains("it-42", Screens(new()).Load(id));

        async Task<bool> TextSavedAsync()
        {
            var item = Assert.Single((await client.RequestAsync("server.shutdownPreview", new { saveScreens = true })).GetProperty("result").GetProperty("items").EnumerateArray());
            Assert.Equal(id, item.GetProperty("id").GetString());
            return item.GetProperty("textSaved").GetBoolean();
        }
    }

    [Fact]
    public async Task TheSwitch_IsTheUsers_AndSaysWhereItIsNotOffered()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        server.SetRestartScreens(new(Path.Combine(server.IsolatedStateRootForTests!, "test-screens"),
            Path.Combine(server.IsolatedStateRootForTests!, "test-screens.json"), new UnprotectedTestKey(), () => BeagleTerm.Utilities.PolicyAnswer.None));
        await using var client = await DaemonWireClient.ConnectAsync(server);
        Assert.True((await client.RequestAsync("savedScreens.get", new { })).GetProperty("result").GetProperty("on").GetBoolean());
        Assert.False((await client.RequestAsync("savedScreens.set", new { on = false })).GetProperty("result").GetProperty("on").GetBoolean());
        Assert.True((await client.RequestAsync("savedScreens.set", new { on = "yes" })).TryGetProperty("error", out _));

        // Told by a window of another computer: an older choice changes nothing, and a time that is none is refused.
        var told = (await client.RequestAsync("savedScreens.set", new { on = true, by = "another-computer", at = 5, age = 3_600_000 })).GetProperty("result");
        Assert.False(told.GetProperty("choice").GetProperty("on").GetBoolean());
        Assert.True((await client.RequestAsync("savedScreens.set", new { on = true, by = "another-computer", at = "now" })).TryGetProperty("error", out _));
    }

    /// <summary>Over the wire, as a window relays it: also an off that somebody wrote by hand, without a name or a time.</summary>
    [Fact]
    public async Task AnOffWrittenByHand_IsTakenByAnotherHost_AsItWasTold()
    {
        await using var mine = Daemon.CreateIsolatedForTests();
        await using var host = Daemon.CreateIsolatedForTests();
        foreach (var server in new[] { mine, host })
        {
            var setting = Path.Combine(server.IsolatedStateRootForTests!, "test-screens.json");
            Directory.CreateDirectory(server.IsolatedStateRootForTests!);
            if (server == mine) File.WriteAllText(setting, """{"On":false}""");
            server.SetRestartScreens(new(Path.Combine(server.IsolatedStateRootForTests!, "test-screens"), setting, new UnprotectedTestKey(), () => BeagleTerm.Utilities.PolicyAnswer.None));
        }
        await using var here = await DaemonWireClient.ConnectAsync(mine);
        await using var there = await DaemonWireClient.ConnectAsync(host);
        var choice = (await here.RequestAsync("savedScreens.get", new { })).GetProperty("result").GetProperty("choice");
        // Nobody knows its age, and the wire leaves out what is null.
        Assert.False(choice.TryGetProperty("age", out _));
        var told = await there.RequestAsync("savedScreens.set",
            new { on = choice.GetProperty("on").GetBoolean(), by = choice.GetProperty("by").GetString(), at = choice.GetProperty("at").GetInt64() });
        Assert.False(told.GetProperty("result").GetProperty("on").GetBoolean());
        Assert.True(told.GetProperty("result").GetProperty("kept").GetBoolean());
    }

    /// <summary>Every reply a window asks about lost work with says that the computer took it (SIMULATED: a file of another start).</summary>
    [Fact]
    public async Task TheWindowsReplies_CarryWhatTheComputerTook()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        LoseAShell(server, "p-lost");
        await using var client = await DaemonWireClient.ConnectAsync(server);
        var sm = (await client.RequestAsync("sm.connect", new { connectionKind = "local" })).GetProperty("result").GetProperty("sessionManagerId").GetString();
        var resumeFor = new[] { "p-lost" };

        foreach (var (method, ask) in new (string, object)[]
        {
            ("sm.listProcesses", new { sessionId = sm, resumeFor }),
            ("sm.reconcile", new { sessionManagerId = "of-the-old-server", resumeFor }),
        })
        {
            var result = (await client.RequestAsync(method, ask)).GetProperty("result");
            var gone = result.GetProperty("continuable").GetProperty("p-lost").GetProperty("gone");
            Assert.Equal(LossCauses.Machine, gone.GetProperty("cause").GetString());
        }
    }

    /// <summary>
    /// The power goes right after a shell was opened again, before any pass wrote what runs. An update can leave the lost shell in the
    /// ledger alone, and then nothing on disk led to its old lines (statewalk model restart-screen: show, nameTheNewOne, restartWhileOpen).
    /// SIMULATED: the next server reads the files of one that did not get to a pass.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReopenedShell_KeepsItsOldLines_WhenThePowerGoesBeforeAPass(bool recordNamesItToo)
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        var root = server.IsolatedStateRootForTests!;
        var record = Path.Combine(root, RestartRecord.FileName);
        RestartScreens Screens() => new(Path.Combine(root, "test-screens"), Path.Combine(root, "test-screens.json"), new UnprotectedTestKey(),
            () => BeagleTerm.Utilities.PolicyAnswer.None);
        var before = Screens();
        before.Begin();
        Assert.True(before.Save("p-lost", "old line", 1));
        // Too old to be a file another server is about to name.
        File.SetLastWriteTimeUtc(before.PathOf("p-lost"), DateTime.UtcNow.AddHours(-1));
        server.SetRestartScreens(Screens());
        new ShutdownLedger(Path.Combine(root, ShutdownLedger.FileName), instanceId: "before").Record(ShutdownPlanner.ActionReplace,
            [new LedgerTerminal("p-lost", "idle", null, "bash") { PlainShell = true, StartedAs = BeagleTerm.SessionServer.TileStarts.DigestOf("bash", ["--norc", "--noprofile"]) }]);
        if (recordNamesItToo) LoseAShell(server, "p-lost");
        await using var client = await DaemonWireClient.ConnectAsync(server);

        var (id, _) = await SpawnAsync(client, null, "p-lost");

        File.WriteAllText(record, File.ReadAllText(record).Replace(Daemon.InstanceId, "gone"));
        var next = new RestartRecord(record, _ => false, _ => false, instanceId: "next", boot: AnotherStart);
        var lost = next.Peek(id);
        Assert.Equal("p-lost", lost?.Entry.ScreenOf);
        Assert.True(lost!.Entry.Shell);
        Assert.NotNull(lost.Entry.Started);
        var screens = Screens();
        screens.Begin();
        screens.Sweep(next.Write(new Dictionary<string, RestartEntry>(), screens.Has)!, []);
        Assert.True(File.Exists(before.PathOf("p-lost")), "the old lines are gone, and the reopened shell has no others");
    }

    [SkippableFact]
    public async Task TwoWindowsOpeningOneLostShell_GetOneShell()
    {
        Skip.IfNot(!OperatingSystem.IsWindows() && File.Exists("/bin/bash"), "process.spawn needs a real bash");
        await using var server = Daemon.CreateIsolatedForTests();
        LoseAShell(server, "p-lost");
        await using var first = await DaemonWireClient.ConnectAsync(server);
        await using var second = await DaemonWireClient.ConnectAsync(server);

        var (id, _) = await SpawnAsync(first, null, "p-lost");
        // Both windows were told that it opens by itself (TileStarts; statewalk model tile-start-race).
        var again = (await SpawnReplyAsync(second, null, "p-lost", "the-second-window")).GetProperty("result");
        Assert.Equal(id, again.GetProperty("processId").GetString());
        Assert.True(again.GetProperty("existing").GetBoolean());
    }

    private static void LoseAShell(Daemon server, string id) =>
        new RestartRecord(Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName), _ => false, _ => false, instanceId: "before", boot: AnotherStart)
            .Write(new Dictionary<string, RestartEntry>
            {
                [id] = new() { Started = RestartCommandLine.Of(["bash"]), Shell = true, Folder = server.IsolatedStateRootForTests },
            });

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        var sw = Stopwatch.StartNew();
        while (!await done())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException("it never came to that");
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// Dismiss sends nothing but the desktop's own message. The record goes with it, unless the row left for another reason.
    /// SIMULATED: the lost terminals were written as another server's part of the file.
    /// </summary>
    [Fact]
    public async Task ALostTerminal_LeavesTheRecord_WhenTheUserDismissesIt_AndNotWhenItMovedOrWasReopened()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        var path = Path.Combine(server.IsolatedStateRootForTests!, RestartRecord.FileName);
        string[] ids = ["p-inline", "p-tile", "p-moved", "p-reopened"];
        new RestartRecord(path, _ => false, _ => false, instanceId: "gone", boot: AnotherStart)
            .Write(ids.ToDictionary(id => id, _ => new RestartEntry { Started = RestartCommandLine.Of(["bash"]), Shell = true }));
        var screens = new RestartScreens(Path.Combine(server.IsolatedStateRootForTests!, "test-screens"),
            Path.Combine(server.IsolatedStateRootForTests!, "test-screens.json"), new UnprotectedTestKey(), () => BeagleTerm.Utilities.PolicyAnswer.None);
        screens.Begin();
        foreach (var id in ids) screens.Save(id, "a line", 1);
        server.SetRestartScreens(screens);
        await using var client = await DaemonWireClient.ConnectAsync(server);
        const string desktop = "d-1";
        await Ok("desktop.create", new { id = desktop, name = "d" });
        await Ok("desktop.addProcess", new { desktopId = desktop, process = new { id = "tile", name = "t", type = "pty", daemonProcessId = "p-tile" } });
        foreach (var id in new[] { "p-inline", "p-moved", "p-reopened" })
            await Ok("desktop.recordAttachment", new { desktopId = desktop, id, kind = "pty", command = "bash" });

        await Ok("desktop.forgetAttachment", new { id = "p-moved", reason = "moved" });
        await Ok("desktop.forgetAttachment", new { id = "p-reopened", reason = "continued" });
        await Ok("desktop.forgetAttachment", new { id = "p-inline" });
        await Ok("desktop.removeProcess", new { processId = "tile" });

        Assert.Null(Read(path).Peek("p-inline"));
        Assert.Null(Read(path).Peek("p-tile"));
        Assert.Equal([false, false, true, true], ids.Select(id => File.Exists(screens.PathOf(id))));
        Assert.NotNull(new RestartRecord(path, _ => false, _ => false, instanceId: "x").Peek("p-moved"));
        Assert.NotNull(new RestartRecord(path, _ => false, _ => false, instanceId: "x").Peek("p-reopened"));

        async Task Ok(string method, object args)
        {
            var reply = await client.RequestAsync(method, args);
            Assert.False(reply.TryGetProperty("error", out var e), $"{method}: {e}");
        }
    }

    /// <summary>The file as the server of the next start of the computer reads it.</summary>
    private static RestartRecord Read(string path) => new(path, _ => false, _ => false, instanceId: "the-next-server", boot: AnotherStart);

    private static async Task UntilAsync(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException("the record never said it");
            await Task.Delay(100);
        }
    }

    private static async Task TypeAsync(DaemonWireClient client, string processId, string text)
    {
        var reply = await client.RequestAsync("process.input", new { processId, data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) });
        Assert.False(reply.TryGetProperty("error", out var e), $"process.input: {e}");
    }

    private static async Task<string> SpawnBashAsync(DaemonWireClient client, string? cwd) => (await SpawnAsync(client, cwd, null)).Id;

    private static async Task<(string Id, string? Cwd)> SpawnAsync(DaemonWireClient client, string? cwd, string? continueOf)
    {
        var spawn = await SpawnReplyAsync(client, cwd, continueOf);
        Assert.False(spawn.TryGetProperty("error", out var e2), $"process.spawn: {e2}");
        var result = spawn.GetProperty("result");
        return (result.GetProperty("processId").GetString()!, result.GetProperty("cwd").GetString());
    }

    private static async Task<System.Text.Json.JsonElement> SpawnReplyAsync(DaemonWireClient client, string? cwd, string? continueOf, string? sessionKey = null)
    {
        var sm = await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
        Assert.False(sm.TryGetProperty("error", out var e1), $"sm.connect: {e1}");
        var smId = sm.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        return await client.RequestAsync("process.spawn",
            new { sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24, cwd, continueOf });
    }
}
