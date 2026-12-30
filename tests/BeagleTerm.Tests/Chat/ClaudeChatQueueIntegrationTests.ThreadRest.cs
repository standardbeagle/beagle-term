using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Chat;

/// <summary>A finished thread is stopped, and its next message starts it again (docs/design/chat-threads.md §4.3).</summary>
public sealed partial class ClaudeChatQueueIntegrationTests
{
    private sealed record StartedThread(string Sm, string Chat, string ItemId, string Id);

    /// <summary>A chat whose waiting message "something else" runs in a thread, its first turn over.</summary>
    private async Task<StartedThread> StartThreadAsync(DaemonWireClient client, string claude)
    {
        var repo = Path.Combine(_bin, "app");
        Directory.CreateDirectory(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "a\n");
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "add", "a.txt");
        await GitAsync(repo, "commit", "-q", "-m", "first");

        var sm = await ConnectAsync(client);
        object Spawn(string? of, string? item) => new
        {
            sessionManagerId = sm, command = claude, args = StreamArgs, usePty = false, cols = 80, rows = 24, cwd = repo,
            threadOf = of, threadItem = item,
        };
        var chat = Ok(await client.RequestAsync("process.spawn", Spawn(null, null)), "process.spawn").GetProperty("processId").GetString()!;
        await GreetAsync(client, chat);
        await SendPromptAsync(client, chat, "/hang");
        var added = await QueueAsync(client, chat, "add", "something else");
        var itemId = added.GetProperty("queue").GetProperty("items")[0].GetProperty("id").GetString()!;
        await QueueAsync(client, chat, "thread", itemId: itemId);
        await UntilAsync(() => LastQueue(client, chat) is { } q && q.GetProperty("items").GetArrayLength() == 1
            && q.GetProperty("items")[0].TryGetProperty("thread", out var t) && t.ValueKind == JsonValueKind.Object, "the thread's folder");
        var thread = Ok(await client.RequestAsync("process.spawn", Spawn(chat, itemId)), "process.spawn thread")
            .GetProperty("processId").GetString()!;
        await UntilAsync(() => LastQueue(client, chat) is { } q && q.GetProperty("threads").GetArrayLength() == 1
            && q.GetProperty("threads")[0].GetProperty("result").ValueKind == JsonValueKind.Object, "the thread's first result");
        return new(sm, chat, itemId, thread);
    }

    /// <summary>What the agent's Stop hook reports, through the terminal's own token.</summary>
    private static async Task SaysDoneAsync(DaemonWireClient client, string pid, string said) =>
        Ok(await client.RequestAsync("process.reportActivity", new
        {
            processId = pid, callerToken = ProcessTokens.Issue(pid), state = "idle", lifecycle = "hook:Stop",
            background = new { tasks = Array.Empty<object>(), wakeups = 0, said },
        }), "process.reportActivity");

    private static List<string> RestStates(DaemonWireClient client, string pid) => client.Notifications()
        .Where(e => Method(e) == "process.rest" && Params(e).GetProperty("processId").GetString() == pid)
        .Select(e => Params(e).GetProperty("state").GetString()!).ToList();

    private static async Task RestAsync(Daemon server, DaemonWireClient client, string pid)
    {
        var processes = server.ProcessHandlerForTests;
        processes.ThreadRestAfter = TimeSpan.Zero;
        // The agent's own connection: one that shows a terminal's token is never a window again.
        await using (var agent = await DaemonWireClient.ConnectAsync(server)) await SaysDoneAsync(agent, pid, "All done.");
        await processes.TickThreadRestsAsync();
        Assert.Equal(ClaudeRestPhase.Resting, processes.ThreadRestsForTest.PhaseOf(pid));
        await UntilAsync(() => RestStates(client, pid).Contains("resting"), "the rest to be announced");
    }

    /// <summary>A thread is an agent: it starts on the account picked for agents, and its chat, which is the person's, does not.</summary>
    [SkippableFact]
    public async Task AThreadStartsOnTheAccountPickedForAgents_AndWakesOnTheSameOne()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            var picked = Directory.CreateDirectory(Path.Combine(_bin, "accounts", "ai")).FullName;
            var normal = server.ProcessHandlerForTests.NormalClaudeConfigFile = Path.Combine(_bin, "normal.json");
            await File.WriteAllTextAsync(normal, """{"hasCompletedOnboarding":true}""");
            server.ProcessHandlerForTests.AgentAccounts = new(new(_ => "/x/ai-usage", (_, _) => Task.FromResult<BeagleTerm.SessionServer.Capabilities.HostToolOutput?>(
                new(JsonSerializer.Serialize(new { accounts = new[] { new { id = "a" } }, pick = "a", launch = picked }), 0))));
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var thread = await StartThreadAsync(client, claude);
            string? AccountOf(string pid) => server.ProcessHandlerForTests.TryGetLiveProcess(pid, out var p)
                ? p.LaunchEnv?.GetValueOrDefault(ClaudeConversationAccount.Variable) : "gone";
            Assert.Equal((picked, null), (AccountOf(thread.Id), AccountOf(thread.Chat)));
            var ready = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(picked, ".claude.json")))!;
            Assert.True(ready["hasCompletedOnboarding"]!.GetValue<bool>());
            Assert.True(Assert.Single(ready["projects"]!.AsObject()).Value!["hasTrustDialogAccepted"]!.GetValue<bool>());

            picked = Path.Combine(_bin, "accounts", "other");
            await RestAsync(server, client, thread.Id);
            await QueueAsync(client, thread.Id, "add", "go on");
            await UntilAsync(() => RestStates(client, thread.Id).Contains("started"), "the thread to start again");
            Assert.EndsWith("ai", AccountOf(thread.Id));
        }
        finally { await server.DisposeAsync(); }
    }

    private static bool Exited(DaemonWireClient client, string pid) => client.Notifications()
        .Any(e => Method(e) == "process.exited" && Params(e).GetProperty("processId").GetString() == pid);

    /// <summary>How often the assistant said <paramref name="answer"/>; the turn's result line repeats it, and is left out.</summary>
    private static int Answers(string output, string answer) => output.Split('\n')
        .Count(l => l.Contains("\"type\":\"assistant\"") && l.Contains(answer));

    [SkippableFact]
    public async Task AFinishedThread_IsStopped_AndItsNextMessageStartsItAgain()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);

            Assert.False(Exited(client, thread), "a rest is not the chat's end");
            Assert.Equal(thread, Assert.Single(server.ProjectWorkForTests.Resting()));

            await QueueAsync(client, thread, "add", "one more thing");
            await UntilAsync(() => Output(client, thread).Contains("Echo: one more thing"), "the answer after the rest");
            Assert.Equal(["resting", "waking", "started", "awake"], RestStates(client, thread));
            Assert.Equal(["something else", "one more thing"], Sent(client, thread));
            Assert.Equal(1, Answers(Output(client, thread), "Echo: something else"));
            Assert.Contains("Resumed session: ", Output(client, thread));
            Assert.Null(server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(thread));
            Assert.False(Exited(client, thread));
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>Nobody asks for the look here: the timer that started with the slots makes it.</summary>
    [SkippableFact]
    public async Task AFinishedThread_IsStoppedByTheTimer_OnceSlotsAreSet()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var processes = server.ProcessHandlerForTests;
            var slots = processes.ThreadSlots;
            processes.ThreadSlots = null; // stops the timer the server started on the real clock
            var clock = new FakeTimeProvider();
            processes.ThreadRestClock = clock;
            processes.ThreadRestAfter = TimeSpan.Zero;
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await using (var agent = await DaemonWireClient.ConnectAsync(server)) await SaysDoneAsync(agent, thread, "All done.");
            clock.Advance(ProcessRpcHandler.ThreadRestTick);
            Assert.Null(processes.ThreadRestsForTest.PhaseOf(thread));

            processes.ThreadSlots = slots;
            clock.Advance(ProcessRpcHandler.ThreadRestTick);
            await UntilAsync(() => RestStates(client, thread).Contains("resting"), "the timer's look to stop the thread");
            Assert.Equal(ClaudeRestPhase.Resting, processes.ThreadRestsForTest.PhaseOf(thread));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task WithNoRoom_AThreadStaysStopped_SaysWhy_AndStartsOnceThereIs()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var slots = Assert.IsType<BacklogService>(server.ProcessHandlerForTests.ThreadSlots);
            slots.MaxRunning = 1;
            var thread = (await StartThreadAsync(client, claude!)).Id;
            Assert.Equal(1, slots.ThreadCount);
            Assert.NotNull(slots.TryTake("another"));
            await RestAsync(server, client, thread);
            await UntilAsync(() => slots.ThreadCount == 0, "the stopped thread's slot");
            Assert.Null(slots.TryTake("another"));

            await QueueAsync(client, thread, "add", "one more thing");
            await UntilAsync(() => LastQueue(client, thread) is { } q && q.GetProperty("paused").GetString() is { } why
                && why.StartsWith("1 of 1 agents running", StringComparison.Ordinal), "the reason it waits");
            Assert.Equal(ClaudeRestPhase.Resting, server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(thread));
            Assert.DoesNotContain("started", RestStates(client, thread));

            slots.Free("another");
            await UntilAsync(() => Output(client, thread).Contains("Echo: one more thing"), "the answer once there was room");
            Assert.Equal(["something else", "one more thing"], Sent(client, thread));
            Assert.Equal(1, slots.ThreadCount);
        }
        finally { await server.DisposeAsync(); }
    }

    private sealed class NoBooking : IBacklogCapacity
    {
        public int Asked;
        public string Name => "fake";
        public BacklogRoom Check(BacklogItem item) => new(BacklogRoom.Free, null);
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            throw new InvalidOperationException("no slot");
        }
    }

    [SkippableFact]
    public async Task ABookingThatFails_KeepsTheMessage_AndIsNotRepeatedAtOnce()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var slots = Assert.IsType<BacklogService>(server.ProcessHandlerForTests.ThreadSlots);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);
            var capacity = new NoBooking();
            slots.Capacity = capacity;
            // "Not at once" is 15 seconds, and a loaded machine can take longer than that over the steps below.
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            server.ProcessHandlerForTests.ActivityClock = clock;

            await QueueAsync(client, thread, "add", "one more thing");
            await UntilAsync(() => LastQueue(client, thread) is { } q
                && q.GetProperty("paused").GetString() == ChatQueuePauses.NoRoom, "the reason it waits");
            await UntilAsync(() => slots.ThreadCount == 0, "the slot it could not use");
            server.ProcessHandlerForTests.RetryWaitingThreads();
            // A refused try passes through Waking, and the freed slot starts one in the background too.
            await UntilAsync(() => server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(thread) == ClaudeRestPhase.Resting,
                "the refused try to be over");
            Assert.Equal(1, Volatile.Read(ref capacity.Asked));
            Assert.Equal("one more thing", LastQueue(client, thread)!.Value.GetProperty("items")[0].GetProperty("text").GetString());

            clock.Advance(TimeSpan.FromSeconds(16));
            server.ProcessHandlerForTests.RetryWaitingThreads();
            await UntilAsync(() => Volatile.Read(ref capacity.Asked) == 2, "the next try, once its time has come");
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>Room for everyone; the server is told to end while a start books it.</summary>
    private sealed class EndsWhileBooking(Action ends) : IBacklogCapacity
    {
        public string Name => "fake";
        public BacklogRoom Check(BacklogItem item) => new(BacklogRoom.Free, null);
        public Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct)
        {
            ends();
            return Task.FromResult<IBacklogGrant?>(null);
        }
    }

    /// <summary>
    /// A server that is ending kills what it starts, and a message handed to that CLI is gone with it. The thread stays at rest
    /// and keeps its message for the next server, whether the end came before it had a slot or after.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndingServer_WakesNoThread_AndKeepsItsMessage(bool toldAfterTheSlot)
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var slots = Assert.IsType<BacklogService>(server.ProcessHandlerForTests.ThreadSlots);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);
            var starts = 0;
            server.ProcessHandlerForTests.BeforeWakeSpawnForTest = () => Interlocked.Increment(ref starts);
            var ends = !toldAfterTheSlot;
            slots.ServerEnds = () => Volatile.Read(ref ends);
            slots.Capacity = new EndsWhileBooking(() => Volatile.Write(ref ends, true));

            await QueueAsync(client, thread, "add", "one more thing");
            await UntilAsync(() => LastQueue(client, thread) is { } q && Paused(q) == BacklogService.ServerEndsText, "the reason it waits");
            await UntilAsync(() => slots.ThreadCount == 0, "the slot it could not use");
            server.ProcessHandlerForTests.RetryWaitingThreads();
            // The slot that came back has the server look again too, at a moment of its own.
            await UntilAsync(() => server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(thread) == ClaudeRestPhase.Resting, "the thread at rest");
            Assert.Equal(0, Volatile.Read(ref starts));
            Assert.Equal("one more thing", LastQueue(client, thread)!.Value.GetProperty("items")[0].GetProperty("text").GetString());
            Assert.Equal(["something else"], Sent(client, thread));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task TheModeTheUserSet_IsBackBeforeTheNextMessage()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            const string plan = """{"type":"control_request","request_id":"m1","request":{"subtype":"set_permission_mode","mode":"plan"}}""";
            Ok(await client.RequestAsync("process.input", new
            {
                processId = thread, data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plan + "\n")),
            }), "process.input set_permission_mode");
            await UntilAsync(() => Output(client, thread).Contains("\"subtype\":\"status\""), "the new mode");

            // Twice: what was set again is remembered for the next time too.
            foreach (var text in new[] { "one more thing", "and another" })
            {
                await RestAsync(server, client, thread);
                var before = Output(client, thread).Length;
                await QueueAsync(client, thread, "add", text);
                await UntilAsync(() => Output(client, thread)[before..].Contains("Echo: " + text), "the answer after the rest");
                var init = Output(client, thread)[before..].Split('\n').Single(l => l.Contains("\"subtype\":\"init\""));
                Assert.Contains("\"permissionMode\":\"plan\"", init);
            }
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AThreadThatCannotStartAgain_KeepsTheMessage_AndResumeSendsItOnce()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);

            var works = await File.ReadAllTextAsync(claude!);
            await File.WriteAllTextAsync(claude!, "#!/bin/sh\nexit 1\n");
            await QueueAsync(client, thread, "add", "one more thing");
            await UntilAsync(() => LastQueue(client, thread) is { } q && Paused(q) == ChatQueuePauses.WakeFailed, "the failed start");
            Assert.Equal("one more thing", LastQueue(client, thread)!.Value.GetProperty("items")[0].GetProperty("text").GetString());
            Assert.Equal(["something else"], Sent(client, thread));

            await File.WriteAllTextAsync(claude!, works);
            await QueueAsync(client, thread, "resume");
            await UntilAsync(() => Output(client, thread).Contains("Echo: one more thing"), "the answer after Resume");
            Assert.Equal(["something else", "one more thing"], Sent(client, thread));
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>
    /// "Press Continue to try again" is said when Continue can work. Said while the failed CLI's exit is still being handled,
    /// a quick Resume found the CLI "not ended", failed too, and the thread never answered.
    /// </summary>
    [SkippableFact]
    public async Task AFailedStart_IsSaidOnlyOnceItsCliIsGone()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);
            var processes = server.ProcessHandlerForTests;

            var whileExiting = new TaskCompletionSource<ClaudeRestPhase?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = processes.ExitObserved;
            processes.ExitObserved = (id, code) =>
            {
                before?.Invoke(id, code);
                if (id == thread) whileExiting.TrySetResult(processes.ThreadRestsForTest.PhaseOf(id));
            };

            await File.WriteAllTextAsync(claude!, "#!/bin/sh\nexit 1\n");
            await QueueAsync(client, thread, "add", "one more thing");
            Assert.Equal(ClaudeRestPhase.Waking, await whileExiting.Task.WaitAsync(TestTimeouts.Hang));
            await UntilAsync(() => LastQueue(client, thread) is { } q && Paused(q) == ChatQueuePauses.WakeFailed, "the failed start");
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AThreadThatMayHaveStarted_IsStartedAgain_ByResumeOnly()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);

            var starts = 0;
            server.ProcessHandlerForTests.BeforeWakeSpawnForTest = () =>
            {
                if (Interlocked.Increment(ref starts) == 1)
                    throw new BeagleTerm.SessionServer.PtyHost.PtyHostSpawnUnsureException(new TimeoutException());
            };
            await QueueAsync(client, thread, "add", "one more thing");
            await UntilAsync(() => LastQueue(client, thread) is { } q && Paused(q) == ChatQueuePauses.WakeUnsure, "the unsure start");

            await QueueAsync(client, thread, "add", "and another");
            Assert.Equal(ClaudeRestPhase.Resting, server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(thread));
            Assert.Equal(1, Volatile.Read(ref starts));
            Assert.Equal(ChatQueuePauses.WakeUnsure, Paused(LastQueue(client, thread)!.Value));

            await QueueAsync(client, thread, "resume");
            await UntilAsync(() => Output(client, thread).Contains("Echo: and another"), "both answers after Resume");
            Assert.Equal(["something else", "one more thing", "and another"], Sent(client, thread));
            Assert.Equal(2, Volatile.Read(ref starts));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AResumeAfterAnUnsureStart_WaitsForRoom_AndIsOverWhenItsMessageIsRemoved()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var slots = Assert.IsType<BacklogService>(server.ProcessHandlerForTests.ThreadSlots);
            slots.MaxRunning = 1;
            var thread = (await StartThreadAsync(client, claude!)).Id;
            await RestAsync(server, client, thread);
            var starts = 0;
            server.ProcessHandlerForTests.BeforeWakeSpawnForTest = () =>
            {
                switch (Interlocked.Increment(ref starts))
                {
                    case 1: throw new BeagleTerm.SessionServer.PtyHost.PtyHostSpawnUnsureException(new TimeoutException());
                    case 2: throw new InvalidOperationException("no CLI was made");
                }
            };
            Task Says(Func<string, bool> why, string what) =>
                UntilAsync(() => LastQueue(client, thread) is { } q && Paused(q) is { } text && why(text), what);
            bool Unsure(string why) => why == ChatQueuePauses.WakeUnsure;
            bool NoRoom(string why) => why.StartsWith("1 of 1 agents running", StringComparison.Ordinal);

            await QueueAsync(client, thread, "add", "one more thing");
            await Says(Unsure, "the unsure start");
            Assert.Null(slots.TryTake("another"));
            await QueueAsync(client, thread, "resume");
            await Says(NoRoom, "the reason it waits");

            var item = LastQueue(client, thread)!.Value.GetProperty("items")[0].GetProperty("id").GetString();
            Ok(await client.RequestAsync("process.queue", new { processId = thread, op = "remove", itemId = item }), "process.queue remove");
            slots.Free("another");
            await QueueAsync(client, thread, "add", "and another");
            await Says(Unsure, "the doubt, said again");
            Assert.Equal(1, Volatile.Read(ref starts));

            Assert.Null(slots.TryTake("another"));
            await QueueAsync(client, thread, "resume");
            await Says(NoRoom, "the reason it waits again");
            slots.Free("another");
            await UntilAsync(() => Volatile.Read(ref starts) == 2, "the start once there was room");
            await Says(Unsure, "the doubt that start did not settle");

            await QueueAsync(client, thread, "resume");
            await UntilAsync(() => Output(client, thread).Contains("Echo: and another"), "the answer");
            Assert.Equal(["something else", "and another"], Sent(client, thread));
            Assert.Equal((3, 1), (Volatile.Read(ref starts), slots.ThreadCount));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AThreadThatAskedSomething_OrSaidNothing_IsNotStopped()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var started = await StartThreadAsync(client, claude!);
            var processes = server.ProcessHandlerForTests;
            processes.ThreadRestAfter = TimeSpan.Zero;

            await processes.TickThreadRestsAsync();
            Assert.Null(processes.ThreadRestsForTest.PhaseOf(started.Id));

            await SaysDoneAsync(client, started.Id, "Both work. Which one do you want?");
            await processes.TickThreadRestsAsync();
            Assert.Null(processes.ThreadRestsForTest.PhaseOf(started.Id));

            // The chat it came from is never stopped, whatever it says.
            await SaysDoneAsync(client, started.Chat, "All done.");
            await processes.TickThreadRestsAsync();
            Assert.Null(processes.ThreadRestsForTest.PhaseOf(started.Chat));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AThreadAtRest_PickedInTheResumeList_IsPointedTo_AndStartsNothing()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var started = await StartThreadAsync(client, claude!);
            await RestAsync(server, client, started.Id);

            var answer = Ok(await client.RequestAsync("process.claudeResume", new
            {
                sessionManagerId = started.Sm, sessionId = server.ProcessHandlerForTests.ThreadRestsForTest.Get(started.Id)!.SessionId,
                command = claude, args = StreamArgs, cwd = _binTemp.Path,
            }), "process.claudeResume");
            Assert.Equal(("elsewhere", "resting", started.Id), (answer.GetProperty("status").GetString(),
                answer.GetProperty("state").GetString(), answer.GetProperty("processId").GetString()));
            Assert.Equal(ClaudeRestPhase.Resting, server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(started.Id));
            Assert.DoesNotContain("waking", RestStates(client, started.Id));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task UndoingAThreadAtRest_BringsTheMessageBack_AndStartsNothing()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var started = await StartThreadAsync(client, claude!);
            await RestAsync(server, client, started.Id);

            var back = await QueueAsync(client, started.Chat, "threadBack", itemId: started.ItemId);
            Assert.Equal("something else", back.GetProperty("queue").GetProperty("items")[0].GetProperty("text").GetString());
            Assert.Null(server.ProcessHandlerForTests.ThreadRestsForTest.PhaseOf(started.Id));
            Assert.DoesNotContain("waking", RestStates(client, started.Id));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AReloadedWindow_IsToldToAttach_AndGetsTheWholeConversationOnce()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            // The app's own connection. Only a window is told what is sent while nobody holds the chat.
            Ok(await client.RequestAsync("desktop.subscribe", new { window = true }), "desktop.subscribe");
            var started = await StartThreadAsync(client, claude!);
            await RestAsync(server, client, started.Id);

            var read = Ok(await client.RequestAsync("process.transcript", new { processId = started.Id }), "process.transcript");
            Assert.Equal("resting", read.GetProperty("rest").GetProperty("state").GetString());
            var before = Output(client, started.Id).Length;

            await QueueAsync(client, started.Id, "add", "one more thing");
            await UntilAsync(() => RestStates(client, started.Id).Contains("awake"), "the thread to be back");
            var said = client.Notifications().Single(e => Method(e) == "process.rest"
                && Params(e).GetProperty("processId").GetString() == started.Id && Params(e).GetProperty("state").GetString() == "started");
            Assert.False(Params(said).GetProperty("held").GetBoolean());

            Ok(await client.RequestAsync("process.attach", new { processId = started.Id, sessionManagerId = started.Sm }), "process.attach");
            await UntilAsync(() => Output(client, started.Id)[before..].Contains("Echo: one more thing"), "the answer after the reload");
            Assert.Equal(1, Answers(Output(client, started.Id)[before..], "Echo: something else"));
            await UntilAsync(() => Sent(client, started.Id).Count > 1, "the message to be shown as sent");
            Assert.Equal(["something else", "one more thing"], Sent(client, started.Id));
        }
        finally { await server.DisposeAsync(); }
    }
}
