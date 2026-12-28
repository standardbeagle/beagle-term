using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// A live upgrade whose terminals live in the PTY host (docs/design/live-upgrade.md §10) — the way it
/// works on Windows, and on any OS with <c>BEAGLE_PTY_HOST=on</c>. No descriptor crosses: the donor sends
/// each terminal's host session and the offset its screen ends at over a named pipe, and the successor
/// attaches from there. Same assertions as <see cref="LiveUpgradeTests"/>: the child's pid, its screen,
/// its output and its token are untouched, and a handover killed at any step loses nothing.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class LiveUpgradeHostTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("luhost");
    private string _root => _temp.File("r");
    private PtyHostRouting.Options _options = null!;

    public Task InitializeAsync()
    {
        _options = PtyHostTests.NewOptions(_root);
        PtyHostRouting.Configure(_options);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            var c = await PtyHostClient.ConnectAsync(_options.PipeName, TimeSpan.FromMilliseconds(500), cts.Token);
            if (c is not null)
                await using (c)
                {
                    foreach (var s in await c.ListAsync(cts.Token))
                        c.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
                    await Task.Delay(200);
                }
        }
        catch (Exception) { /* the host is gone */ }
        await PtyHostRouting.ResetForTestsAsync();
        _temp.Dispose();
    }

    private static void SkipUnlessShell() =>
        Skip.IfNot(OperatingSystem.IsWindows() || File.Exists("/bin/bash"), "needs bash (Linux) or Windows PowerShell");

    private async Task<HostSessionInfo?> HostSessionOfAsync(int pid)
    {
        var client = await PtyHostRouting.ClientForAsync(_options.PipeName, CancellationToken.None);
        return (await client.ListAsync(CancellationToken.None)).FirstOrDefault(s => s.Pid == pid);
    }

    [SkippableFact]
    public async Task Upgrade_ThroughTheHost_KeepsTheChildItsScreenItsOutputAndItsToken()
    {
        SkipUnlessShell();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (processId, pid, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            Assert.NotNull(await HostSessionOfAsync(pid));
            var token = ProcessTokens.TokenOf(processId);

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            string? adoptArg = null;
            var outcome = await donor.UpgradeAsync(arg => { adoptArg = arg; adoption = LiveUpgradeTests.AdoptAsync(successor, arg); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            Assert.StartsWith(HandoverWire.PipePrefix, adoptArg);
            Assert.Equal(1, outcome.Moved);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            Assert.True(LiveUpgradeTests.IsAlive(pid), $"child {pid} survived the donor's exit");
            Assert.Equal(processId, ProcessTokens.ProcessOf(token));
            Assert.True((await HostSessionOfAsync(pid))?.Attached, "the successor holds the host session");

            await using var client = await DaemonWireClient.ConnectAsync(successor);
            var list = LiveUpgradeTests.Result(await client.RequestAsync("process.list", new { sessionManagerId = smId }), "process.list");
            Assert.Contains(processId, list.GetRawText());
            var preview = LiveUpgradeTests.Result(await client.RequestAsync("process.preview", new { processIds = new[] { processId } }), "process.preview").GetRawText();
            Assert.True(preview.Contains(LiveUpgradeTests.Marker), $"the successor's screen was seeded with the donor's: {preview}");

            var attach = await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach: {err}");
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => s.Contains(LiveUpgradeTests.Marker), "the donor's screen, painted by the successor");
            var before = await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) >= 0, "a tick");
            var first = LiveUpgradeTests.MaxTick(before);
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) > first + 3, "ticks continuing after the upgrade");

            // The successor controls the child it adopted: its kill goes through the host session it now holds.
            await client.RequestAsync("process.kill", new { processId });
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (LiveUpgradeTests.IsAlive(pid) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(100);
            Assert.False(LiveUpgradeTests.IsAlive(pid), "process.kill on the successor ended the child in the host");
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>
    /// The fake agent behind a <c>/claude</c> chat: a pipes process that streams numbered JSON lines once a prompt starts
    /// its turn, and ends the turn with a <c>result</c> line on <c>stop</c>.
    /// </summary>
    [SkippableFact]
    public async Task APipesChatTheHostRuns_IsNotCutOff_SoAnUpgradeWithNothingElse_HasNoImpact()
    {
        // A /claude chat the PTY host runs moves on an upgrade, so the live preview (what LiveUpgradePolicy and the
        // window decide by) must count it as moving, not cut off, and the donor must post no "ended" note for it.
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the fake agent is a bash script");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(donor);
            var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                .GetProperty("sessionManagerId").GetString()!;
            var spawned = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
            {
                sessionManagerId = smId, command = "bash", args = new[] { "-c", PipesAgent }, usePty = false, cols = 80, rows = 24,
            }), "process.spawn (pipes)");
            var chatId = spawned.GetProperty("processId").GetString()!;
            Assert.NotNull(await HostSessionOfAsync(spawned.GetProperty("pid").GetInt32()));
            LiveUpgradeTests.Result(await client.RequestAsync("process.input", new { processId = chatId, data = Convert.ToBase64String("go\n"u8.ToArray()), turnStart = true }), "process.input (turnStart)");
            await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => LineNumbers(s).Count >= 2, "the chat's turn to stream");

            var preview = LiveUpgradeTests.Result(await client.RequestAsync("server.shutdownPreview", new { liveUpgrade = true }), "server.shutdownPreview");
            Assert.True(preview.GetProperty("liveUpgrade").GetBoolean(), preview.ToString());
            Assert.Equal(1, preview.GetProperty("moving").GetInt32());
            Assert.Equal(0, preview.GetProperty("total").GetInt32());
            Assert.Equal(0, preview.GetProperty("chats").GetInt32());
            Assert.Empty(preview.GetProperty("terminals").EnumerateArray());
            Assert.True(preview.GetProperty("noImpact").GetBoolean(), preview.ToString());
            Assert.Empty(donor.UpgradeCutLinesNow());
        }
        finally
        {
            await donor.DisposeAsync();
        }
    }

    internal const string PipesAgent =
        "loop() { i=0; while :; do echo \"{\\\"type\\\":\\\"assistant\\\",\\\"n\\\":$i}\"; i=$((i+1)); sleep 0.03; done; }\n" +
        "while IFS= read -r line; do\n" +
        "  case \"$line\" in\n" +
        "    stop) kill $L 2>/dev/null; wait $L 2>/dev/null; echo '{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false}';;\n" +
        "    *) loop & L=$!;;\n" +
        "  esac\n" +
        "done\n";

    internal static List<int> LineNumbers(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text, "\"n\":(\\d+)").Select(m => int.Parse(m.Groups[1].Value)).ToList();

    private static async Task<JsonElement> ActivityOfAsync(DaemonWireClient client, string processId)
    {
        var rows = LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetProperty("processes");
        return rows.EnumerateArray().Single(r => r.GetProperty("processId").GetString() == processId).Clone();
    }

    private static async Task<string> StateOfAsync(DaemonWireClient client, string processId) =>
        (await ActivityOfAsync(client, processId)).GetProperty("state").GetString()!;

    internal static async Task<JsonElement> TurnStateAsync(DaemonWireClient client, string smId, string processId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var reply = await client.RequestAsync("process.list", new { sessionManagerId = smId });
            if (reply.TryGetProperty("result", out var result))
                foreach (var p in result.GetProperty("processes").EnumerateArray())
                    if (p.GetProperty("processId").GetString() == processId) return p.GetProperty("turnState").Clone();
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"process.list never listed {processId}: {reply}");
            await Task.Delay(100);
        }
    }

    [SkippableFact]
    public async Task Upgrade_ThroughTheHost_DoesNotInterruptAnAgent_MidTurnOrWaitingOnTheUser()
    {
        // The whole of what "an upgrade does not interrupt an agent" means: a /claude chat (a pipes process) streaming
        // in the middle of a turn, a terminal agent whose hooks said it is working, and one waiting on the user's
        // answer to a question it asked. After the upgrade the same children run, the stream has no gap and no
        // repeat, the turn ends on the successor, and each verdict is what it was — the question still needs input.
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the fake agents are bash scripts");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(donor);
            var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                .GetProperty("sessionManagerId").GetString()!;

            // The /claude chat: in the host, mid-turn.
            var spawned = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
            {
                sessionManagerId = smId, command = "bash", args = new[] { "-c", PipesAgent }, usePty = false, cols = 80, rows = 24,
            }), "process.spawn (pipes)");
            var chatId = spawned.GetProperty("processId").GetString()!;
            var chatPid = spawned.GetProperty("pid").GetInt32();
            Assert.NotNull(await HostSessionOfAsync(chatPid));
            LiveUpgradeTests.Result(await client.RequestAsync("process.input", new { processId = chatId, data = Convert.ToBase64String("go\n"u8.ToArray()), turnStart = true }), "process.input (turnStart)");
            await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => LineNumbers(s).Count >= 5, "the chat's turn to stream");
            Assert.True((await TurnStateAsync(client, smId, chatId)).GetProperty("turnOrdinal").GetInt64() == 1);

            // A terminal agent its hooks say is working, and one waiting on its question.
            var (workerId, workerPid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "worker");
            var (askerId, askerPid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor, "asker");
            LiveUpgradeTests.Result(await client.RequestAsync("process.reportActivity", new
            {
                processId = workerId, callerToken = ProcessTokens.TokenOf(workerId), state = "working",
                lifecycle = "hook:UserPromptSubmit", evidence = "a prompt",
            }), "process.reportActivity");
            LiveUpgradeTests.Result(await client.RequestAsync("surface.post", new
            {
                @as = askerId, callerToken = ProcessTokens.TokenOf(askerId), id = "plan", kind = "markdown", title = "Ship it?",
                data = new { markdown = "# Plan" }, actions = new object[] { new { id = "approve", label = "Approve" } },
            }), "surface.post");
            await using var asker = await DaemonWireClient.ConnectAsync(donor);
            asker.Send("surface.waitEvent", new { @as = askerId, callerToken = ProcessTokens.TokenOf(askerId), surfaceId = "plan", waitMs = 120_000 });
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (await StateOfAsync(client, askerId) != "needs-input" && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(50);
            Assert.Equal("needs-input", await StateOfAsync(client, askerId));
            Assert.Equal("working", await StateOfAsync(client, workerId));

            // A second question, answered once the successor has read the disk; the asker got the answer but never
            // acknowledged it.
            var token = ProcessTokens.TokenOf(askerId);
            LiveUpgradeTests.Result(await client.RequestAsync("surface.post", new
            {
                @as = askerId, callerToken = token, id = "name", kind = "markdown", title = "Which name?",
                data = new { markdown = "# Name" }, actions = new object[] { new { id = "short", label = "Short" } },
            }), "surface.post (name)");
            LiveUpgradeTests.Result(await client.RequestAsync("surface.waitEvent", new { @as = askerId, callerToken = token, surfaceId = "name", waitMs = 1 }), "surface.waitEvent (name)");
            successor = Daemon.CreateSuccessorForTests(donor);
            await using var window = await DaemonWireClient.ConnectAsync(donor);
            LiveUpgradeTests.Result(await window.RequestAsync("surface.list", new { window = true, subscribe = true }), "surface.list (window)");
            LiveUpgradeTests.Result(await window.RequestAsync("surface.action", new { ownerProcessId = askerId, id = "name", actionId = "short" }), "surface.action");
            var none = Array.Empty<string>();
            var given = LiveUpgradeTests.Result(await client.RequestAsync("surface.waitEvent", new { @as = askerId, callerToken = token, surfaceId = "name", ack = none }), "surface.waitEvent (answer)")
                .GetProperty("events")[0].GetProperty("eventId").GetString()!;

            var succ = successor;
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(arg => { adoption = LiveUpgradeTests.AdoptAsync(succ, arg); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            Assert.Equal(3, outcome.Moved);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            foreach (var pid in new[] { chatPid, workerPid, askerPid })
                Assert.True(LiveUpgradeTests.IsAlive(pid), $"child {pid} survived the donor's exit");
            Assert.True((await HostSessionOfAsync(chatPid))?.Attached, "the successor holds the chat's host session");

            await using var next = await DaemonWireClient.ConnectAsync(successor);
            // The donor's window has not subscribed here yet, and no program is told that the user has none.
            Assert.True(LiveUpgradeTests.Result(await next.RequestAsync("surface.publish", new
            {
                @as = askerId, callerToken = token, name = "rows",
                document = new { kind = "table", title = "Rows", columns = new[] { "a" }, rows = new[] { new { cells = new { a = 1 } } } },
            }), "surface.publish").GetProperty("window").GetBoolean());
            // The verdicts the donor held: before anything polls again here, and before any new output could say so.
            Assert.Equal("working", await StateOfAsync(next, workerId));
            Assert.Equal("needs-input", await StateOfAsync(next, askerId));
            var question = await ActivityOfAsync(next, askerId);
            Assert.Contains("Ship it?", question.GetProperty("evidence").GetString());

            // The asker's long-poll follows the daemon (as bctl does): its question is here, still asked.
            var repoll = next.Send("surface.waitEvent", new { @as = askerId, callerToken = ProcessTokens.TokenOf(askerId), surfaceId = "plan", waitMs = 120_000 });
            await Task.Delay(200);
            Assert.Null(next.TryFindReply(repoll));
            Assert.Equal("needs-input", await StateOfAsync(next, askerId));

            // The answer nobody acknowledged is given again, under the id it had, until it is; its post is answered here too.
            async Task<string[]> NameAnswersAsync(string[] ack) => LiveUpgradeTests.Result(await next.RequestAsync("surface.waitEvent",
                    new { @as = askerId, callerToken = token, surfaceId = "name", ack }), "surface.waitEvent (successor)")
                .GetProperty("events").EnumerateArray().Select(e => e.GetProperty("eventId").GetString()!).ToArray();
            Assert.Equal([given], await NameAnswersAsync(none));
            Assert.Empty(await NameAnswersAsync([given]));
            var posts = LiveUpgradeTests.Result(await next.RequestAsync("post.list", new { all = true }), "post.list").GetProperty("posts");
            Assert.Equal("answered", posts.EnumerateArray().Single(p => p.GetProperty("title").GetString() == "Which name?").GetProperty("state").GetString());

            // The chat: the same turn, still open, and a stream with no byte lost or repeated — an attach replays the
            // retained transcript from the top (the donor's chunks, then the successor's).
            var turn = await TurnStateAsync(next, smId, chatId);
            Assert.Equal((1L, 0L), (turn.GetProperty("turnOrdinal").GetInt64(), turn.GetProperty("completedOrdinal").GetInt64()));
            var attach = await next.RequestAsync("process.attach", new { processId = chatId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach: {err}");
            var atAttach = LineNumbers(await LiveUpgradeTests.WaitForOutputAsync(next, chatId, s => LineNumbers(s).Count > 0, "the replay")).Max();
            var text = await LiveUpgradeTests.WaitForOutputAsync(next, chatId, s => LineNumbers(s).Max() > atAttach + 20, "the stream to continue on the successor");
            LiveUpgradeTests.Result(await next.RequestAsync("process.input", new { processId = chatId, data = Convert.ToBase64String("stop\n"u8.ToArray()) }), "process.input (stop)");
            text = await LiveUpgradeTests.WaitForOutputAsync(next, chatId, s => s.Contains("\"type\":\"result\""), "the turn's result");
            var numbers = LineNumbers(text);
            Assert.Equal(Enumerable.Range(0, numbers.Count), numbers);
            sw.Restart();
            while ((await TurnStateAsync(next, smId, chatId)).GetProperty("completedOrdinal").GetInt64() != 1 && sw.Elapsed < TestTimeouts.Hang)
                await Task.Delay(50);
            Assert.Equal(1, (await TurnStateAsync(next, smId, chatId)).GetProperty("completedOrdinal").GetInt64());

            foreach (var id in new[] { chatId, workerId, askerId }) await next.RequestAsync("process.kill", new { processId = id });
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    [SkippableTheory]
    [InlineData("adopter-after-fds")]
    [InlineData("donor-after-ready")]
    [InlineData("adopter-after-released")]
    public async Task HandoverThroughTheHost_KilledMidway_LosesNothing(string failAt)
    {
        SkipUnlessShell();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var successor = Daemon.CreateSuccessorForTests(donor);
        try
        {
            var (processId, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);

            Task? adoption = null;
            LiveUpgradeFaults.Override = failAt;
            Daemon.UpgradeOutcome outcome;
            try
            {
                outcome = await donor.UpgradeAsync(arg => { adoption = LiveUpgradeTests.AdoptAsync(successor, arg); return 0; }, CancellationToken.None);
            }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.False(outcome.Upgraded, "an upgrade with a failure injected must not report success");
            if (adoption is not null)
            {
                try { await adoption.WaitAsync(TestTimeouts.Hang); } catch (Exception) { /* the injected failure */ }
            }
            Assert.False(donor.HandedOver);
            Assert.True(LiveUpgradeTests.IsAlive(pid), $"child {pid} survived the failed handover");

            // The donor still serves the terminal: a new client attaches and sees its screen and fresh ticks
            // (the donor's read found the session taken by the failed successor and attached again).
            await using var client = await DaemonWireClient.ConnectAsync(donor);
            var attach = await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach on the donor: {err}");
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => s.Contains(LiveUpgradeTests.Marker), "the donor's own screen");
            var before = await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) >= 0, "a tick");
            var first = LiveUpgradeTests.MaxTick(before);
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) > first + 3, "ticks continuing on the donor");

            await client.RequestAsync("process.kill", new { processId });
        }
        finally
        {
            await donor.DisposeAsync();
            await successor.DisposeAsync();
        }
    }

    /// <summary>One terminal the daemon starts itself and one in the host: what a host that could not be started for a while leaves.</summary>
    private async Task<((string Id, int Pid) Direct, (string Id, int Pid) Hosted)> StartOneOfEachAsync(Daemon daemon)
    {
        PtyHostRouting.Configure(null);
        var (direct, directPid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(daemon);
        PtyHostRouting.Configure(_options);
        var (hosted, hostedPid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(daemon);
        Assert.Null(await HostSessionOfAsync(directPid));
        Assert.NotNull(await HostSessionOfAsync(hostedPid));
        return ((direct, directPid), (hosted, hostedPid));
    }

    private static async Task AssertGoesOnAsync(Daemon daemon, params (string Id, int Pid)[] terminals)
    {
        foreach (var (id, pid) in terminals)
        {
            Assert.True(LiveUpgradeTests.IsAlive(pid), $"child {pid} is gone");
            await using var client = await DaemonWireClient.ConnectAsync(daemon);
            var attach = await client.RequestAsync("process.attach", new { processId = id, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach: {err}");
            var before = await LiveUpgradeTests.WaitForOutputAsync(client, id, s => s.Contains(LiveUpgradeTests.Marker) && LiveUpgradeTests.MaxTick(s) >= 0, "its screen and a tick");
            var first = LiveUpgradeTests.MaxTick(before);
            await LiveUpgradeTests.WaitForOutputAsync(client, id, s => LiveUpgradeTests.MaxTick(s) > first + 3, "ticks going on");
        }
    }

    [SkippableFact]
    public async Task TerminalsInsideAndOutsideTheHost_MoveTogether()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "a terminal outside the host moves by its descriptor, on Linux");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (direct, hosted) = await StartOneOfEachAsync(donor);
            Assert.Null(donor.ReadinessForLiveUpgrade().Reason);
            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(arg => { adoption = LiveUpgradeTests.AdoptAsync(successor, arg); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            Assert.Equal(2, outcome.Moved);
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            await AssertGoesOnAsync(successor, direct, hosted);
            Assert.True((await HostSessionOfAsync(hosted.Pid))?.Attached, "the successor holds the host session");
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    /// <summary>Stopped at any step, or offered to a build that does not read such a mix, neither terminal is lost.</summary>
    [SkippableTheory]
    [InlineData("adopter-before-mixed-terminals", "format")]
    [InlineData("adopter-after-fds", null)]
    [InlineData("donor-after-ready", null)]
    [InlineData("adopter-after-released", null)]
    public async Task AMixThatCannotMove_StaysWhole(string failAt, string? stage)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "a terminal outside the host moves by its descriptor, on Linux");
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        var successor = Daemon.CreateSuccessorForTests(donor);
        try
        {
            var (direct, hosted) = await StartOneOfEachAsync(donor);
            Task? adoption = null;
            LiveUpgradeFaults.Override = failAt;
            Daemon.UpgradeOutcome outcome;
            try { outcome = await donor.UpgradeAsync(arg => { adoption = LiveUpgradeTests.AdoptAsync(successor, arg); return 0; }, CancellationToken.None); }
            finally { LiveUpgradeFaults.Override = null; }
            Assert.False(outcome.Upgraded);
            if (stage is not null) Assert.Equal(stage, outcome.Stage);
            try { await adoption!.WaitAsync(TestTimeouts.Hang); } catch (Exception) { /* the injected failure */ }
            Assert.False(donor.HandedOver);
            await AssertGoesOnAsync(donor, direct, hosted);
        }
        finally
        {
            await donor.DisposeAsync();
            await successor.DisposeAsync();
        }
    }

    /// <summary>What a Linux host is set to by default: a chat goes to the host, a terminal is the daemon's own, and an upgrade cuts neither.</summary>
    [SkippableFact]
    public async Task WithTheHostForPipesOnly_AChatAndATerminal_BothGoOn()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the default of a Linux host");
        PtyHostRouting.Configure(_options with { Terminals = false });
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        Daemon? successor = null;
        try
        {
            var (terminal, terminalPid, smId) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            int chatPid;
            string chat;
            await using (var client = await DaemonWireClient.ConnectAsync(donor))
            {
                var spawned = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
                {
                    sessionManagerId = smId, command = "bash", args = new[] { "-c", PipesAgent }, usePty = false, cols = 80, rows = 24,
                }), "process.spawn (pipes)");
                (chat, chatPid) = (spawned.GetProperty("processId").GetString()!, spawned.GetProperty("pid").GetInt32());
                Assert.NotNull(await HostSessionOfAsync(chatPid));
                Assert.Null(await HostSessionOfAsync(terminalPid));
            }
            Assert.Empty(donor.UpgradeCutLinesNow());

            successor = Daemon.CreateSuccessorForTests(donor);
            Task? adoption = null;
            var outcome = await donor.UpgradeAsync(arg => { adoption = LiveUpgradeTests.AdoptAsync(successor, arg); return 0; }, CancellationToken.None);
            Assert.True(outcome.Upgraded, $"upgrade refused at {outcome.Stage}: {outcome.Reason}");
            await adoption!.WaitAsync(TestTimeouts.Hang);
            await donor.DisposeAsync();

            await AssertGoesOnAsync(successor, (terminal, terminalPid));
            Assert.True(LiveUpgradeTests.IsAlive(chatPid), "the chat went on");
            await using var after = await DaemonWireClient.ConnectAsync(successor);
            LiveUpgradeTests.Result(await after.RequestAsync("process.attach", new { processId = chat, cols = 80, rows = 24 }), "process.attach (chat)");
            LiveUpgradeTests.Result(await after.RequestAsync("process.input", new { processId = chat, data = Convert.ToBase64String("go\n"u8.ToArray()), turnStart = true }), "process.input");
            await LiveUpgradeTests.WaitForOutputAsync(after, chat, s => LineNumbers(s).Count >= 2, "the chat answering the successor");
        }
        finally
        {
            await donor.DisposeAsync();
            if (successor is not null) await successor.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ADaemonStoppedWithoutAHandover_EndsItsTerminals_AsBefore()
    {
        // The host must not turn an ordinary stop into leaked terminals: a daemon that is disposed (not
        // handed over) closes what it spawned, in the host as it did directly.
        SkipUnlessShell();
        var donor = Daemon.CreateIsolatedForTests();
        await donor.StartAsync();
        int pid;
        try
        {
            (_, pid, _) = await LiveUpgradeTests.StartTickingTerminalAsync(donor);
            Assert.NotNull(await HostSessionOfAsync(pid));
        }
        finally
        {
            await donor.DisposeAsync();
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (LiveUpgradeTests.IsAlive(pid) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(100);
        Assert.False(LiveUpgradeTests.IsAlive(pid), "disposing the daemon ended its terminal in the host");
    }
}
