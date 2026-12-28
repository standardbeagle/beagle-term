using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The requests that reach a daemon while it hands over, over the wire, in a real hand-over between two daemons
/// (<see cref="LiveUpgradeTests"/> says how): what a client is told is done is so in the daemon that serves afterwards,
/// whichever that is. The order of the calls is modelled in tests/Statewalk/models/handover-requests-race.kdl.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeRequestTests
{
    private static JsonElement Result(JsonElement reply, string what) => LiveUpgradeTests.Result(reply, what);

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() : null;

    private static async Task<DaemonWireClient> WindowAsync(Daemon daemon)
    {
        var client = await DaemonWireClient.ConnectAsync(daemon);
        Result(await client.RequestAsync("client.supersede", new { clientIds = Array.Empty<string>(), window = true }), "client.supersede");
        return client;
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    public async Task ARequestDuringTheHandOver_IsDoneByTheDaemonThatServesNext(string? fault)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, _, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            var token = ProcessTokens.TokenOf(processId);
            successor = Daemon.CreateSuccessorForTests(donor); // has read every file before any of this
            await using var window = await WindowAsync(donor);
            await using var terminal = await DaemonWireClient.ConnectAsync(donor);

            async Task<string> AskAsync(string id)
            {
                Result(await terminal.RequestAsync("surface.post", new
                {
                    callerToken = token, id, kind = "markdown", title = id, carrier = "mcp",
                    data = new { markdown = "Go?" }, actions = new[] { new { id = "approve", label = "Approve" } },
                }), "surface.post");
                // Waiting for the press is what makes it a question to the user.
                Result(await terminal.RequestAsync("surface.waitEvent", new { callerToken = token, surfaceId = id, waitMs = 1, ack = Array.Empty<string>() }), "surface.waitEvent");
                return Result(await window.RequestAsync("post.list", new { all = true }), "post.list").GetProperty("posts").EnumerateArray()
                    .Single(p => p.GetProperty("title").GetString() == id).GetProperty("id").GetString()!;
            }
            var answered = await AskAsync("answered");
            var dismissed = await AskAsync("dismissed");
            var mail = Result(await terminal.RequestAsync("msg.send", new { to = processId, text = "before", callerToken = token }), "msg.send")
                .GetProperty("messageId").GetString()!;

            var sent = new Dictionary<string, (DaemonWireClient Client, int Id)>();
            donor.WhileRequestsWaitForTests = async () =>
            {
                void Send(DaemonWireClient client, string method, object args) => sent[method] = (client, client.Send(method, args));
                Send(terminal, "msg.ack", new { ids = new[] { mail }, callerToken = token });
                Send(terminal, "msg.send", new { to = processId, text = "during", callerToken = token });
                Send(window, "post.answer", new { id = answered, actionId = "approve" });
                Send(window, "post.dismiss", new { ids = new[] { dismissed } });
                Send(window, "desktop.create", new { id = "d1", name = "During" });
                Send(window, "process.rename", new { processId, name = "renamed" });
                Send(terminal, "msg.recv", new { callerToken = token });
                Send(window, "process.spawn", new { sessionManagerId = smId, command = "bash", args = new[] { "--norc" }, cols = 80, rows = 24 });
                using var bound = new CancellationTokenSource(TestTimeouts.Hang);
                while (donor.HandoverGateForTests.Unsettled < 5) await Task.Delay(5, bound.Token);
                // A read is answered meanwhile.
                Result(await window.RequestAsync("health", new { }), "health");
                Assert.All(sent.Values, s => Assert.Null(s.Client.TryFindReply(s.Id)));
            };

            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = fault;
            try { outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.Equal(fault is null, outcome.Upgraded);

            var replies = new Dictionary<string, JsonElement>();
            foreach (var (method, (client, id)) in sent) replies[method] = await client.AwaitReplyAsync(id);
            foreach (var method in new[] { "msg.ack", "msg.send", "post.answer", "post.dismiss", "desktop.create", "process.rename" })
                Result(replies[method], method);
            if (fault is null)
            {
                // Nothing was done, and both clients ask again by themselves: bctl, and the window's held spawn.
                Assert.Equal("upgrading", Reason(replies["msg.recv"]));
                Assert.Equal("draining", Reason(replies["process.spawn"]));
                Assert.True(await donor.HandoverGateForTests.SettledAsync(TestTimeouts.Hang));
                await adoption!.WaitAsync(TestTimeouts.Hang);
                await donor.DisposeAsync();
            }
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));

            await using var after = await WindowAsync(fault is null ? successor : donor);
            static string[] Texts(JsonElement reply) =>
                [.. Result(reply, "msg.recv").GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!)];
            // The msg.recv of a failed hand-over was answered, and reading takes: nothing orders it against the msg.send and msg.ack
            // sent beside it, so the new message is in its reply or still waiting, never both and never neither.
            string[] taken = fault is null ? [] : Texts(replies["msg.recv"]);
            var left = Texts(await after.RequestAsync("msg.recv", new { callerToken = token, peek = true }));
            Assert.DoesNotContain("before", left);
            // The user's two acts nobody waited on are mail too (AnswerMail), once each, whichever daemon took them.
            static bool IsAct(string m) => m.StartsWith("[beagleterm] The user ", StringComparison.Ordinal);
            var acts = taken.Concat(left).Where(IsAct).ToList();
            Assert.Equal(2, acts.Count);
            Assert.Single(acts, m => m.Contains("answered \"answered\"", StringComparison.Ordinal));
            Assert.Single(acts, m => m.Contains("dismissed \"dismissed\"", StringComparison.Ordinal));
            Assert.Equal(["during"], taken.Concat(left).Where(m => m != "before" && !IsAct(m)));
            foreach (var id in new[] { answered, dismissed })
                Assert.NotEqual("open", Result(await after.RequestAsync("post.get", new { id }), "post.get").GetProperty("post").GetProperty("state").GetString());
            Assert.Contains("During", Result(await after.RequestAsync("desktop.list", new { }), "desktop.list").GetRawText());
            Assert.Contains("renamed", Result(await after.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
            if (fault is not null)
                await after.RequestAsync("process.kill", new { processId = Result(replies["process.spawn"], "process.spawn").GetProperty("processId").GetString() });
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The successor is bound and has not taken the terminals over yet. A client that is new there was told that nothing runs, and
    /// started a second copy of what does (tests/Statewalk/models/checked/requests-before-adoption.kdl).
    /// </summary>
    [SkippableFact]
    public async Task ARequestToTheSuccessor_BeforeItHasTheTerminals_IsAnsweredWithThem()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        DaemonWireClient? early = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            successor = Daemon.CreateSuccessorForTests(donor);
            DaemonWireClient? left = null;
            var asked = new Dictionary<string, int>();
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path =>
            {
                adoption = LiveUpgradeTests.AdoptAsync(successor, path, bound: async () =>
                {
                    early = await DaemonWireClient.ConnectAsync(successor);
                    foreach (var method in new[] { "operation.list", "process.listActivity" }) asked[method] = early.Send(method, new { });
                    // Gives up and asks again elsewhere: what it asked here must not be done as well.
                    left = await DaemonWireClient.ConnectAsync(successor);
                    left.Send("desktop.create", new { id = "left", name = "left-behind" });
                    Result(await left.RequestAsync("health", new { }), "health");
                    left.HangUp();
                    await left.Served!.WaitAsync(TestTimeouts.Hang);
                    // The donor asks this one who serves.
                    Result(await early.RequestAsync("health", new { }), "health");
                    // Unheld, a list answers in milliseconds.
                    await Task.Delay(500);
                    Assert.All(asked.Values, id => Assert.Null(early.TryFindReply(id)));
                });
                return 0;
            }, CancellationToken.None);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            Assert.True(outcome.Upgraded);
            foreach (var (method, id) in asked)
                Assert.Contains(processId, Result(await early!.AwaitReplyAsync(id), method).GetRawText());
            Assert.DoesNotContain("left-behind", Result(await early!.RequestAsync("desktop.list", new { }), "desktop.list").GetRawText());
            await left!.DisposeAsync();
            await early.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            if (early is not null) await early.DisposeAsync();
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The successor has the terminals and the old daemon has not stopped yet, so the window's connection still leads there: what the
    /// user types reaches the program, and no list says that the terminal has ended (tests/Statewalk/models/checked/terminal-let-go.kdl).
    /// </summary>
    [SkippableFact]
    public async Task WhatIsTypedOnAnOldConnection_OnceTheSuccessorServes_ReachesTheTerminal()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        using var folder = TestTempDir.Create("typed-after-handover");
        var file = Path.Combine(folder.Path, "typed");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (agentsOwn, _, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "typed-session");
            await using var window = await WindowAsync(donor);
            Result(await window.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "typed-session" }), "sm.connect");
            var processId = Result(await window.RequestAsync("process.spawn", new
            {
                sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile" }, cols = 80, rows = 24,
            }), "process.spawn").GetProperty("processId").GetString()!;
            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            Assert.True((await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None)).Upgraded);
            await adoption!.WaitAsync(TestTimeouts.Hang);

            Result(await window.RequestAsync("process.input", new { processId, data = Keys($"echo typed > '{file}'\r") }), "process.input");
            using (var bound = new CancellationTokenSource(TestTimeouts.Hang))
                while (!File.Exists(file) || !(await File.ReadAllTextAsync(file, bound.Token)).Contains("typed")) await Task.Delay(5, bound.Token);
            // An agent is refused as before the upgrade, on its old connection and on a new one: no window is attached yet, and it is still the user's
            // (tests/Statewalk/models/checked/hold-through-upgrade.kdl).
            foreach (var daemon in new[] { donor, successor })
            {
                await using var agent = await DaemonWireClient.ConnectAsync(daemon);
                Assert.Equal("user-held", Reason(await agent.RequestAsync("process.input", new { processId, data = Keys("x") })));
                Assert.Equal("user-held", Reason(await agent.RequestAsync("process.kill", new { processId })));
            }
            // Nor does it become the holder, in the first request of a connection that says whose it is.
            await using (var agent = await DaemonWireClient.ConnectAsync(successor))
                Assert.Equal("user-held", Reason(await agent.RequestAsync("process.attach", new { processId, callerToken = ProcessTokens.TokenOf(agentsOwn) })));
            Assert.Contains(processId, Result(await window.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
            // It would list no terminal: no answer, and the window asks the next daemon when this connection ends.
            // Nor is one that names the session, which the successor serves only when this daemon has gone.
            int[] lists = [window.Send("sm.listProcesses", new { sessionManagerId = smId }), window.Send("process.list", new { sessionManagerId = smId })];
            Result(await window.RequestAsync("health", new { }), "health");
            Assert.All(lists, id => Assert.Null(window.TryFindReply(id)));

            await donor.DisposeAsync();
            // The session itself is kept for the window as well, once the successor has rebuilt it.
            await using (var agent = await DaemonWireClient.ConnectAsync(successor))
                Assert.Equal("user-held", Reason(await agent.RequestAsync("sm.attach", new { sessionManagerId = smId, callerToken = ProcessTokens.TokenOf(agentsOwn) })));
            await using var after = await WindowAsync(successor);
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// A request to type that the old daemon has not finished when the successor serves (a stand-in, held at the gate): its
    /// terminal is still known, and nothing is passed on before it is done (tests/Statewalk/models/checked/terminal-let-go.kdl).
    /// </summary>
    [SkippableFact]
    public async Task AKeyStillBeingWritten_WhenTheSuccessorServes_FindsItsTerminal()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        donor.LetGoTimeoutForTests = TestTimeouts.Hang;
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            successor = Daemon.CreateSuccessorForTests(donor);
            var gate = donor.HandoverGateForTests;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var there = false;
            var key = gate.RunAsync(HandoverRule.HereThenPassOn, "process.input", async () =>
            {
                await release.Task.WaitAsync(TestTimeouts.Hang);
                there = donor.ProcessHandlerForTests.TryGetLiveProcess(processId, out _);
            }, () => Task.CompletedTask);

            Task? adoption = null;
            var upgrade = donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            // The next keys are written as well, until one has to wait: the old daemon is letting its terminals go.
            var passedOnEarly = false;
            Task Next() => gate.RunAsync(HandoverRule.HereThenPassOn, "process.input", () => Task.CompletedTask, () =>
            {
                passedOnEarly |= !release.Task.IsCompleted;
                return Task.CompletedTask;
            });
            Task next;
            using (var bound = new CancellationTokenSource(TestTimeouts.Hang))
                while ((next = Next()).IsCompleted && !passedOnEarly && !upgrade.IsCompleted) await Task.Delay(5, bound.Token);
            release.TrySetResult();

            await key.WaitAsync(TestTimeouts.Hang);
            var outcome = await upgrade.WaitAsync(TestTimeouts.Hang);
            Assert.True(outcome.Upgraded, $"{outcome.Stage}: {outcome.Reason}");
            await next.WaitAsync(TestTimeouts.Hang);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            Assert.False(passedOnEarly, "the next key went to the successor while one was still being written here");
            Assert.True(there, "the terminal was forgotten while a key for it was still being written");

            await donor.DisposeAsync();
            await using var after = await WindowAsync(successor);
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// Numbered keys typed all through a hand-over, by a window that hears no answer and sends every one again afterwards: the program
    /// has each once, in order, whichever daemon wrote it (tests/Statewalk/models/typed-once.kdl).
    /// </summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    public async Task NumberedKeysTypedThroughAHandOver_AndSentAgain_AreTypedOnce(string? fault)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        using var folder = TestTempDir.Create("numbered-through-handover");
        var file = Path.Combine(folder.Path, "typed");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (_, _, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "numbered-session");
            await using var window = await WindowAsync(donor);
            Result(await window.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "numbered-session" }), "sm.connect");
            var processId = Result(await window.RequestAsync("process.spawn", new
            {
                sessionManagerId = smId, command = "bash", args = new[] { "--norc", "--noprofile", "-c", $"stty -echo; cat > '{file}'" }, cols = 80, rows = 24,
            }), "process.spawn").GetProperty("processId").GetString()!;
            object Key(int seq, bool again) => new { processId, data = Keys($"{seq}\n"), typist = "block-1", typed = new { run = 1, seq, again } };
            using var bound = new CancellationTokenSource(TestTimeouts.Hang);
            while (!File.Exists(file)) await Task.Delay(5, bound.Token);

            var last = 0;
            using var over = new CancellationTokenSource();
            var typing = Task.Run(async () =>
            {
                while (!over.IsCancellationRequested)
                {
                    window.Send("process.input", Key(++last, again: false));
                    await Task.Delay(2, bound.Token);
                }
            });
            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            LiveUpgradeFaults.Override = fault;
            try
            {
                var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
                Assert.Equal(fault is null, outcome.Upgraded);
            }
            finally
            {
                LiveUpgradeFaults.Override = null;
                await over.CancelAsync();
            }
            await typing.WaitAsync(TestTimeouts.Hang);
            if (fault is null) await adoption!.WaitAsync(TestTimeouts.Hang);
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));

            // Called off, the window never lost its link, and the terminal is still its own.
            await using var reconnected = fault is null ? await WindowAsync(successor) : null;
            var after = reconnected ?? window;
            for (var seq = 1; seq <= last; seq++) Result(await after.RequestAsync("process.input", Key(seq, again: true)), $"key {seq} sent again");
            Result(await after.RequestAsync("process.input", Key(++last, again: false)), "the next key");
            string[] lines;
            do
            {
                await Task.Delay(5, bound.Token);
                lines = await File.ReadAllLinesAsync(file, bound.Token);
            } while (lines.LastOrDefault() != $"{last}");
            Assert.Equal(Enumerable.Range(1, last).Select(n => $"{n}"), lines);
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    private static string Keys(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// The backlog starts work nobody asks for at that moment, so no request gate holds it. An item running before the
    /// hand-over stays running, and one queued during it is started once, by the daemon that serves afterwards
    /// (tests/Statewalk/models/checked/backlog-handover.kdl).
    /// </summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    [InlineData("donor-backlog-not-saved")]
    [InlineData("donor-file-not-saved")]
    [InlineData("donor-record-not-saved")]
    public async Task ABacklogItemQueuedDuringTheHandOver_IsStartedOnce_ByTheDaemonThatServesNext(string? fault)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        using var folder = TestTempDir.Create("backlog-handover");
        var starts = new System.Collections.Concurrent.ConcurrentQueue<(string By, string Item)>();
        void Drive(Daemon daemon, string name)
        {
            var backlog = daemon.BacklogForTests;
            backlog.HasSession = () => true;
            backlog.Capacity = null;
            backlog.IsLive = _ => true;
            backlog.FactsOf = _ => null;
            backlog.ProjectRoot = project => Directory.CreateDirectory(Path.Combine(folder.Path, project)).FullName;
            backlog.Start = (item, _, _, _) =>
            {
                starts.Enqueue((name, item.Id));
                return Task.FromResult(BeagleTerm.SessionServer.Backlog.BacklogStartResult.Started("p-" + item.Id));
            };
        }
        static string Add(Daemon daemon, string project) => daemon.BacklogForTests.Add(new(
            project, project, BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        async Task StartedAsync(string item)
        {
            using var bound = new CancellationTokenSource(TestTimeouts.Hang);
            while (starts.All(s => s.Item != item)) await Task.Delay(5, bound.Token);
        }

        var donor = Daemon.CreateIsolatedForTests();
        Drive(donor, "donor");
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, _, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            successor = Daemon.CreateSuccessorForTests(donor); // has read the queue's file, empty
            Drive(successor, "successor");
            var before = Add(donor, "a");
            await StartedAsync(before);
            string? during = null;
            donor.WhileRequestsWaitForTests = async () =>
            {
                during = Add(donor, "b");
                await donor.BacklogForTests.TickAsync(CancellationToken.None);
            };

            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = fault;
            try { outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.Equal(fault is null, outcome.Upgraded);
            if (fault is null) await adoption!.WaitAsync(TestTimeouts.Hang);
            else await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));
            // Refused over a save: said to whoever wants to upgrade, who waits, and tries again after a minute.
            if (fault is not null)
            {
                var now = Environment.TickCount64;
                donor.TicksForTests = () => now;
                Assert.Equal(fault.StartsWith("donor-", StringComparison.Ordinal), donor.NotSavedForUpgrade() is not null);
                now += (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
                Assert.Null(donor.NotSavedForUpgrade());
            }

            await StartedAsync(during!);
            // A tick of either daemon more: nothing is started again. Not during another tick, which would skip this one.
            Assert.True(fault is null || await donor.BacklogForTests.SettledAsync(TestTimeouts.Hang));
            Assert.True(fault is not null || await successor.BacklogForTests.SettledAsync(TestTimeouts.Hang));
            await donor.BacklogForTests.TickAsync(CancellationToken.None);
            await successor.BacklogForTests.TickAsync(CancellationToken.None);
            Assert.Equal([("donor", before), (fault is null ? "successor" : "donor", during!)], starts);

            await using var after = await WindowAsync(fault is null ? successor : donor);
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// A program that cannot move, and a disk that takes no record of it: the upgrade is refused, everything runs on in the old daemon,
    /// and the next try, with the disk in order, ends the program on record
    /// (tests/Statewalk/models/checked/upgrade-needs-its-record.kdl).
    /// </summary>
    [SkippableFact]
    public async Task AnUpgradeThatCannotRecordWhatItEnds_IsRefused_AndWorksOnceItCan()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? refused = null, successor = null;
        try
        {
            var (moves, _, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            string stays;
            await using (var window = await WindowAsync(donor))
                stays = Result(await window.RequestAsync("process.spawn", new { sessionManagerId = smId, command = "sleep", args = new[] { "600" }, usePty = false }),
                    "process.spawn").GetProperty("processId").GetString()!;
            var ledger = Path.Combine(donor.IsolatedStateRootForTests!, BeagleTerm.SessionServer.Shutdown.ShutdownLedger.FileName);
            File.Delete(ledger);
            Directory.CreateDirectory(ledger);
            File.WriteAllText(Path.Combine(ledger, "full"), "");

            refused = Daemon.CreateSuccessorForTests(donor);
            refused.KeepStateRootOnDisposeForTests = true;
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(refused, path); return 0; }, CancellationToken.None);
            Assert.False(outcome.Upgraded);
            Assert.Equal("save", outcome.Stage);
            Assert.StartsWith(BeagleTerm.SessionServer.Shutdown.ShutdownLedger.NotSavedWords, outcome.Reason);
            Assert.StartsWith(BeagleTerm.SessionServer.Shutdown.ShutdownLedger.NotSavedWords, donor.NotSavedForUpgrade());
            await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));
            Assert.False(donor.HandedOver);
            Assert.True(donor.ProcessHandlerForTests.TryGetLiveProcess(moves, out _));
            Assert.True(donor.ProcessHandlerForTests.TryGetLiveProcess(stays, out _));

            Directory.Delete(ledger, recursive: true);
            var later = Environment.TickCount64 + (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
            donor.TicksForTests = () => later;
            Assert.Null(donor.NotSavedForUpgrade());
            successor = Daemon.CreateSuccessorForTests(donor);
            outcome = await donor.UpgradeAsync(path => { adoption = LiveUpgradeTests.AdoptAsync(successor, path); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"{outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            // Read as a later daemon would: both of these have the test process's instance id.
            var next = new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(ledger, "next");
            Assert.NotNull(next.Peek(stays));
            Assert.Null(next.Peek(moves));
            await donor.DisposeAsync();
            await using var after = await WindowAsync(successor);
            await after.RequestAsync("process.kill", new { processId = moves });
        }
        finally
        {
            await donor.DisposeAsync();
            if (refused is not null) await refused.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The fleet's leases on the host that keeps them. While requests wait, the holder gives the machine back, the terminal next in line
    /// renews its place and a third asks for the machine: afterwards one terminal has it, in the daemon that serves and in its file.
    /// </summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("adopter-after-released")]
    public async Task ALeaseThatChangesHandsDuringTheHandOver_HasOneHolder(string? fault)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests(hub: true);
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var holder = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            var next = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            var third = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            string? Token(string processId) => ProcessTokens.TokenOf(processId);
            await using var window = await WindowAsync(donor);
            Result(await window.RequestAsync("fleet.addResource", new { name = "box", kind = "e2e" }), "fleet.addResource");
            await using var first = await DaemonWireClient.ConnectAsync(donor);
            await using var second = await DaemonWireClient.ConnectAsync(donor);
            await using var last = await DaemonWireClient.ConnectAsync(donor);
            async Task<(string Id, string State)> LeaseAsync(DaemonWireClient client, string processId)
            {
                var lease = Result(await client.RequestAsync("fleet.lease", new { target = "box", callerToken = Token(processId) }), "fleet.lease").GetProperty("lease");
                return (lease.GetProperty("id").GetString()!, lease.GetProperty("state").GetString()!);
            }
            var held = await LeaseAsync(first, holder);
            var queued = await LeaseAsync(second, next);
            Assert.Equal(("held", "queued"), (held.State, queued.State));

            int release = 0, renew = 0, lease = 0;
            donor.WhileRequestsWaitForTests = async () =>
            {
                release = first.Send("fleet.release", new { leaseId = held.Id, callerToken = Token(holder) });
                renew = second.Send("fleet.renew", new { leaseId = queued.Id, callerToken = Token(next) });
                lease = last.Send("fleet.lease", new { target = "box", callerToken = Token(third) });
                using var bound = new CancellationTokenSource(TestTimeouts.Hang);
                while (donor.HandoverGateForTests.Unsettled < 3) await Task.Delay(5, bound.Token);
            };

            Task? adoption = null;
            Daemon.UpgradeOutcome outcome;
            LiveUpgradeFaults.Override = fault;
            try
            {
                outcome = await donor.UpgradeAsync(path =>
                {
                    // As the real one starts: it reads the leases when the old daemon has let go of the endpoint.
                    adoption = Task.Run(async () =>
                    {
                        using var launch = (await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--adopt", path]))!;
                        successor = Daemon.CreateSuccessorForTests(donor);
                        await successor.StartAsync();
                        await launch.CompleteAsync(successor);
                    });
                    return 0;
                }, CancellationToken.None);
            }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.Equal(fault is null, outcome.Upgraded);

            Assert.Equal(held.Id, Result(await first.AwaitReplyAsync(release), "fleet.release").GetProperty("released")[0].GetProperty("id").GetString());
            var asked = await last.AwaitReplyAsync(lease);
            if (fault is null)
            {
                Assert.Equal("upgrading", Reason(asked));
                Assert.True(await donor.HandoverGateForTests.SettledAsync(TestTimeouts.Hang));
                Assert.Null(second.TryFindReply(renew)); // its terminal renews at the next daemon
                await adoption!.WaitAsync(TestTimeouts.Hang);
                await donor.DisposeAsync();
            }
            else
            {
                await Assert.ThrowsAnyAsync<Exception>(() => adoption!.WaitAsync(TestTimeouts.Hang));
                Result(asked, "fleet.lease");
                Result(await second.AwaitReplyAsync(renew), "fleet.renew");
            }

            var serving = fault is null ? successor! : donor;
            await using var after = await DaemonWireClient.ConnectAsync(serving);
            // Both that had no answer, or were told to, ask the daemon that serves now.
            if (fault is null)
            {
                Assert.Equal("held", Result(await after.RequestAsync("fleet.renew", new { leaseId = queued.Id, callerToken = Token(next) }), "fleet.renew")
                    .GetProperty("lease").GetProperty("state").GetString());
                Assert.Equal("queued", (await LeaseAsync(after, third)).State);
            }
            var status = Result(await after.RequestAsync("fleet.status", new { }), "fleet.status");
            Assert.Equal(queued.Id, Assert.Single(Assert.Single(status.GetProperty("resources").EnumerateArray()).GetProperty("held").EnumerateArray()).GetString());
            Assert.Equal([(next, "held"), (third, "queued")], status.GetProperty("leases").EnumerateArray()
                .Select(l => (l.GetProperty("holder").GetProperty("processId").GetString()!, l.GetProperty("state").GetString()!)).OrderBy(l => l.Item2));
            // What the next daemon would read.
            Assert.Equal([next], FleetLeaseFile.Beside(new FleetResourceFile(Path.Combine(serving.IsolatedStateRootForTests!, "fleet-resources.json"))).Load()
                .Where(l => l.State == "held").Select(l => l.ProcessId));
            foreach (var id in new[] { holder, next, third }) await after.RequestAsync("process.kill", new { processId = id });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>The next daemon has read the lease file and does not serve yet: a connection that ends at the old one writes nothing there.</summary>
    [SkippableFact]
    public async Task AConnectionThatEndsAtTheOldDaemon_LeavesTheNextOnesLeaseFileAlone()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests(hub: true);
        Daemon? successor = null;
        try
        {
            await donor.StartAsync();
            var holder = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            var waiting = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            await using var window = await WindowAsync(donor);
            Result(await window.RequestAsync("fleet.addResource", new { name = "box", kind = "e2e" }), "fleet.addResource");
            Result(await window.RequestAsync("fleet.lease", new { target = "box", callerToken = ProcessTokens.TokenOf(holder) }), "fleet.lease");
            var before = donor.ClientIdsForTests.ToHashSet();
            await using var waiter = await DaemonWireClient.ConnectAsync(donor);
            Result(await waiter.RequestAsync("fleet.lease", new { target = "box", callerToken = ProcessTokens.TokenOf(waiting), whileConnected = true }), "fleet.lease");
            var waiterId = Assert.Single(donor.ClientIdsForTests, id => !before.Contains(id));
            var file = Path.Combine(donor.IsolatedStateRootForTests!, "fleet-leases.json");
            Assert.True(File.Exists(file));

            var written = true;
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(path =>
            {
                adoption = Task.Run(async () =>
                {
                    using var launch = (await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--adopt", path]))!;
                    File.Delete(file);
                    donor.HandlerForTests<FleetRpcHandler>().CleanupClient(waiterId);
                    written = File.Exists(file);
                    successor = Daemon.CreateSuccessorForTests(donor);
                    await successor.StartAsync();
                    await launch.CompleteAsync(successor);
                });
                return 0;
            }, CancellationToken.None);

            Assert.True(outcome.Upgraded);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            Assert.False(written);
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>A request that outlasts the wait calls the upgrade off, with everything served meanwhile; once it has ended the upgrade is tried again by itself.</summary>
    [SkippableFact]
    public async Task AnUpgradeARequestCalledOff_IsTriedAgainWhenTheRequestHasEnded()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            donor.RequestDrainTimeoutForTests = TimeSpan.FromMilliseconds(50);
            donor.RequestRetryWait = TestTimeouts.Hang;
            var processId = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            var slow = new TaskCompletionSource();
            var running = donor.HandoverGateForTests.RunAsync(HandoverRule.PassOn, "a slow request", () => slow.Task, () => Task.CompletedTask);

            var tries = 0;
            Task? calledOff = null, adoption = null;
            var outcome = await donor.UpgradeAsync(path =>
            {
                if (++tries > 1)
                {
                    successor = Daemon.CreateSuccessorForTests(donor);
                    adoption = LiveUpgradeTests.AdoptAsync(successor, path);
                    return 0;
                }
                calledOff = Task.Run(async () =>
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => LiveUpgradeLaunch.ReceiveIfAskedAsync(["--adopt", path]));
                    // Served here between the two tries, as if no upgrade had been asked for.
                    await using var client = await WindowAsync(donor);
                    Result(await client.RequestAsync("process.rename", new { processId, name = "renamed" }), "process.rename");
                    slow.SetResult();
                });
                return 0;
            }, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

            Assert.True(outcome.Upgraded, $"{outcome.Stage}: {outcome.Reason}");
            Assert.Equal(2, tries);
            await calledOff!;
            await running;
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();
            await using var after = await DaemonWireClient.ConnectAsync(successor!);
            Assert.Contains("renamed", Result(await after.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
            await after.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// Only "no such process" says that a program has ended. When its handle cannot be opened for another reason, the old daemon keeps it
    /// and the upgrade is tried again, three times in all (tests/Statewalk/models/checked/exit-after-upgrade.kdl).
    /// </summary>
    [SkippableTheory]
    [InlineData(UnixHandles.EMfile, 1, 2, true)]
    [InlineData(UnixHandles.EMfile, int.MaxValue, Daemon.MaxRequestTries, false)]
    [InlineData(UnixHandles.EMfile, 1, 1, true, true)] // none left at all: called off before a new daemon is started
    [InlineData(UnixHandles.ESrch, 1, 1, true)]
    [InlineData(UnixHandles.EInval, 1, 1, true)]
    public async Task AProgramWhoseHandleCannotBeOpened_IsNotTakenForEnded(int error, int failures, int tries, bool upgraded, bool noneLeft = false)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        if (!OperatingSystem.IsLinux()) return;
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        var pid = 0;
        try
        {
            donor.HandlesRetryWait = TimeSpan.FromMilliseconds(50);
            (var processId, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            var opened = 0;
            donor.OpenPidfdForTests = p => p == Environment.ProcessId == noneLeft && ++opened <= failures ? (-1, error) : (UnixHandles.PidfdOpen(p), UnixHandles.LastError);

            var started = 0;
            Task? adoption = null;
            var calledOff = new List<Task>();
            var outcome = await donor.UpgradeAsync(path =>
            {
                if (++started == tries && upgraded)
                {
                    successor = Daemon.CreateSuccessorForTests(donor);
                    adoption = LiveUpgradeTests.AdoptAsync(successor, path);
                }
                else calledOff.Add(Assert.ThrowsAnyAsync<Exception>(() => LiveUpgradeLaunch.ReceiveIfAskedAsync(["--adopt", path])));
                return 0;
            }, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

            Assert.True((upgraded, tries) == (outcome.Upgraded, started), $"upgraded {outcome.Upgraded} after {started} of {tries} tries; {outcome.Stage}: {outcome.Reason}");
            await Task.WhenAll(calledOff).WaitAsync(TestTimeouts.Hang);
            if (upgraded) await adoption!.WaitAsync(TestTimeouts.Hang);
            else Assert.Equal(("handles", "too many files are open to hand the running programs over"), (outcome.Stage, outcome.Reason));
            Assert.True(opened >= failures || !upgraded);
            if (error is UnixHandles.ESrch or UnixHandles.EInval) return; // this one was said to have ended

            // Whoever has it now has it running, and serves it.
            if (upgraded) await donor.DisposeAsync();
            await using var client = await WindowAsync(successor ?? donor);
            Result(await client.RequestAsync("process.attach", new { processId }), "process.attach");
            var seen = await LiveUpgradeTests.WaitForOutputAsync(client, processId, now => now.Contains("tick-", StringComparison.Ordinal), "its screen");
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, now => now.Length > seen.Length, "more output");
            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
            if (pid > 0) UnixHandles.kill(pid, 9);
        }
    }

    /// <summary>The tries are counted and the wait between them is bounded: the refusal then goes to whoever asked, which the window tells the user.</summary>
    [SkippableTheory]
    [InlineData(false, 1)]
    [InlineData(true, Daemon.MaxRequestTries)]
    public async Task AnUpgradeThatRequestsKeepCallingOff_IsRefusedInTheEnd(bool eachEnds, int tries)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade is Linux-only in this build");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        try
        {
            donor.RequestDrainTimeoutForTests = TimeSpan.FromMilliseconds(50);
            donor.RequestRetryWait = eachEnds ? TestTimeouts.Hang : TimeSpan.FromMilliseconds(50);
            var processId = (await LiveUpgradeTests.StartTickingTerminalAsync(donor)).ProcessId;
            var requests = new List<TaskCompletionSource>();
            var running = new List<Task>();
            var adopters = new List<Task>();
            var outcome = await donor.UpgradeAsync(path =>
            {
                var slow = new TaskCompletionSource();
                requests.Add(slow);
                running.Add(donor.HandoverGateForTests.RunAsync(HandoverRule.PassOn, "a slow request", () => slow.Task, () => Task.CompletedTask));
                adopters.Add(Task.Run(async () =>
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => LiveUpgradeLaunch.ReceiveIfAskedAsync(["--adopt", path]));
                    if (eachEnds) slow.TrySetResult();
                }));
                return 0;
            }, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

            Assert.Equal((false, "requests"), (outcome.Upgraded, outcome.Stage));
            Assert.Equal(tries, requests.Count);
            foreach (var r in requests) r.TrySetResult();
            await Task.WhenAll(running.Concat(adopters)).WaitAsync(TestTimeouts.Hang);
            await using var client = await WindowAsync(donor);
            Result(await client.RequestAsync("process.rename", new { processId, name = "still here" }), "process.rename");
            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
        }
    }
}
