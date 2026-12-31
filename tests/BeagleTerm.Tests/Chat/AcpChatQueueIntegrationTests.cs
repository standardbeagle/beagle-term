using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The prompt queue (design §6.1) end to end: a real in-process daemon, the real <c>acp.*</c> handler and a
/// real (mock) agent process (<c>Fixtures/mock-acp.js</c>, whose <c>/slow &lt;ms&gt;</c> prompt holds a turn
/// open and ends it "cancelled" on <c>session/cancel</c>). Skips rather than lies when node is unavailable.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AcpChatQueueIntegrationTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9171);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private sealed class Conn : IAsyncDisposable
    {
        public required NetworkStream Stream { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }
        public List<JsonElement> Notifications { get; } = [];

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            Stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync()
    {
        var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        return new Conn
        {
            Stream = stream,
            Reader = new StreamReader(stream, leaveOpen: true),
            Writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true },
        };
    }

    private BeagleTerm.SessionServer.AcpRpcHandler Handler => (BeagleTerm.SessionServer.AcpRpcHandler)typeof(BeagleTerm.SessionServer.SessionServer)
        .GetField("_acpHandler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_server)!;

    private static bool IsProgress(JsonElement e)
        => e.TryGetProperty("method", out var m) && m.GetString() == "$/progress";

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object parameters)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(id, method, parameters));
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("id", out var replyId) && replyId.ValueKind == JsonValueKind.Number && replyId.GetInt32() == id)
                return el;
            if (el.TryGetProperty("method", out _) && !IsProgress(el)) conn.Notifications.Add(el);
        }
    }

    /// <summary>Reads notifications (keeping every one) until <paramref name="done"/> holds of what was read.</summary>
    private static async Task ReadUntilAsync(Conn conn, Func<List<JsonElement>, bool> done)
    {
        using var timeout = TestTimeouts.HangToken();
        while (!done(conn.Notifications))
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("method", out _) && !IsProgress(el)) conn.Notifications.Add(el);
        }
    }

    private static string? Method(JsonElement e) => e.TryGetProperty("method", out var m) ? m.GetString() : null;

    private static List<string> Deltas(IEnumerable<JsonElement> stream) => stream
        .Where(e => Method(e) == "acp.delta")
        .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
        .ToList();

    /// <summary>The prompts the daemon handed to the agent from the queue, in order (<c>sent</c> on <c>acp.queue</c>).</summary>
    private static List<string> Sent(IEnumerable<JsonElement> stream) => stream
        .Where(e => Method(e) == "acp.queue"
            && e.GetProperty("params").TryGetProperty("sent", out var s) && s.ValueKind == JsonValueKind.Object)
        .Select(e => e.GetProperty("params").GetProperty("sent").GetProperty("text").GetString() ?? "")
        .ToList();

    private static string? Outcome(JsonElement idle)
        => idle.GetProperty("params").GetProperty("turnState").TryGetProperty("lastOutcome", out var last)
           && last.TryGetProperty("outcome", out var o) ? o.GetString() : null;

    private async Task<Conn> CreateChatAsync(string sessionId, string command)
    {
        var conn = await ConnectAsync();
        var created = await RequestAsync(conn, "acp.create", new { sessionId, command, cwd = AppContext.BaseDirectory });
        Assert.False(created.TryGetProperty("error", out _), "create must succeed");
        await ReadUntilAsync(conn, n => n.Any(e => Method(e) == "acp.created"));
        var queues = conn.Notifications.First(e => Method(e) == "acp.created").GetProperty("params");
        Assert.True(queues.TryGetProperty("queues", out var q) && q.GetBoolean(), "the daemon says it keeps a queue");
        return conn;
    }

    /// <summary>A talk about a project ("Plan work") names its model: the agent is on it before it answers the first prompt.</summary>
    [SkippableFact]
    public async Task AChatStartedOnAModel_IsOnIt_BeforeItsFirstPrompt_AndAnEffortTheAgentHasNotIsSaid()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        await using var conn = await ConnectAsync();
        var created = await RequestAsync(conn, "acp.create", new
            { sessionId = "on-model", command, cwd = AppContext.BaseDirectory, initialPrompt = "first", model = "mock/model-b", effort = "high" });
        Assert.False(created.TryGetProperty("error", out _));
        await ReadUntilAsync(conn, n => Deltas(n).Any(d => d.Contains("Echo: first", StringComparison.Ordinal)));

        var on = conn.Notifications.FindIndex(e => Method(e) == "acp.configOptions" && e.GetRawText().Contains("\"currentValue\":\"mock/model-b\"", StringComparison.Ordinal));
        Assert.InRange(on, 0, conn.Notifications.FindIndex(e => Method(e) == "acp.delta") - 1);
        Assert.Contains(conn.Notifications, e => Method(e) == "acp.error" && e.GetRawText().Contains("uses its own setting", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AModelTheAgentNeverAnswersAbout_DoesNotHoldTheChat()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        Handler.SettingWait = TimeSpan.FromMilliseconds(50);
        await using var conn = await ConnectAsync();
        var created = await RequestAsync(conn, "acp.create", new { sessionId = "silent", command, cwd = AppContext.BaseDirectory, initialPrompt = "first", model = "mock/silent" });
        Assert.False(created.TryGetProperty("error", out _));
        await ReadUntilAsync(conn, n => Deltas(n).Any(d => d.Contains("Echo: first", StringComparison.Ordinal)));
        Assert.Contains(conn.Notifications, e => Method(e) == "acp.error" && e.GetRawText().Contains("could not be set", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task PromptsQueuedDuringATurn_AreSentOnePerTurnEnd_InOrder()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        await using var conn = await CreateChatAsync("queue-order", command!);

        var input = await RequestAsync(conn, "acp.input", new { sessionId = "queue-order", content = "/slow 1500" });
        Assert.False(input.TryGetProperty("error", out _));

        var first = await RequestAsync(conn, "acp.queue", new { sessionId = "queue-order", op = "add", text = "first" });
        var second = await RequestAsync(conn, "acp.queue", new { sessionId = "queue-order", op = "add", text = "second" });
        Assert.False(first.TryGetProperty("error", out _));
        var items = second.GetProperty("result").GetProperty("queue").GetProperty("items");
        Assert.Equal(["first", "second"], items.EnumerateArray().Select(i => i.GetProperty("text").GetString()).ToArray());

        await ReadUntilAsync(conn, n => Deltas(n).Contains("Echo: second"));

        Assert.Equal(["first", "second"], Sent(conn.Notifications));
        var deltas = Deltas(conn.Notifications);
        var slowDone = deltas.IndexOf("Slow: done");
        var echoFirst = deltas.IndexOf("Echo: first");
        var echoSecond = deltas.IndexOf("Echo: second");
        Assert.True(slowDone >= 0 && slowDone < echoFirst && echoFirst < echoSecond,
            $"one prompt per turn end, in order: {string.Join(" | ", deltas)}");

        // Each queued prompt began its own turn only after the previous turn's idle.
        var methods = conn.Notifications.Select(Method).ToList();
        var sentAt = conn.Notifications.Select((e, i) => (e, i))
            .Where(x => Method(x.e) == "acp.queue" && x.e.GetProperty("params").TryGetProperty("sent", out var s)
                && s.ValueKind == JsonValueKind.Object).Select(x => x.i).ToList();
        var idles = methods.Select((m, i) => (m, i)).Where(x => x.m == "acp.idle").Select(x => x.i).ToList();
        Assert.True(idles.Count >= 2 && idles[0] < sentAt[0] && idles[1] < sentAt[1],
            $"sent before its turn's predecessor ended: {string.Join(",", methods)}");
    }

    [SkippableFact]
    public async Task InterruptAndSend_CancelsTheTurn_AndSendsOnceItEndsCancelled()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        await using var conn = await CreateChatAsync("queue-interrupt", command!);

        await RequestAsync(conn, "acp.input", new { sessionId = "queue-interrupt", content = "/slow 60000" });
        await ReadUntilAsync(conn, n => Deltas(n).Contains("Slow: start"));

        var reply = await RequestAsync(conn, "acp.queue", new { sessionId = "queue-interrupt", op = "interrupt", text = "urgent" });
        Assert.False(reply.TryGetProperty("error", out _));

        await ReadUntilAsync(conn, n => Deltas(n).Contains("Echo: urgent"));
        Assert.Equal(["urgent"], Sent(conn.Notifications));
        Assert.DoesNotContain("Slow: done", Deltas(conn.Notifications));

        // The stopped turn ended as a cancellation, and the prompt went only after it.
        var idle = conn.Notifications.First(e => Method(e) == "acp.idle");
        Assert.Equal("cancelled", Outcome(idle));
        var idleAt = conn.Notifications.IndexOf(idle);
        var sentAt = conn.Notifications.FindIndex(e => Method(e) == "acp.queue"
            && e.GetProperty("params").TryGetProperty("sent", out var s) && s.ValueKind == JsonValueKind.Object);
        Assert.True(idleAt < sentAt);
    }

    [SkippableFact]
    public async Task Attach_CarriesTheQueue_AndCloseForgetsIt()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conn = await CreateChatAsync("queue-attach", command!);
        await RequestAsync(conn, "acp.input", new { sessionId = "queue-attach", content = "/slow 60000" });
        await RequestAsync(conn, "acp.queue", new { sessionId = "queue-attach", op = "add", text = "kept" });
        await conn.DisposeAsync();

        await using var again = await ConnectAsync();
        // The daemon releases the dropped client asynchronously; retry the attach until it has.
        using (var timeout = TestTimeouts.HangToken())
        {
            while (true)
            {
                var r = await RequestAsync(again, "acp.attach", new { sessionId = "queue-attach", correlationId = "c2" });
                if (!r.TryGetProperty("error", out _)) break;
                await Task.Delay(50, timeout.Token);
            }
        }
        await ReadUntilAsync(again, n => n.Any(e => Method(e) == "acp.attached"));
        var attached = again.Notifications.First(e => Method(e) == "acp.attached");
        var items = attached.GetProperty("params").GetProperty("queue").GetProperty("items");
        Assert.Equal("kept", items[0].GetProperty("text").GetString());

        var closed = await RequestAsync(again, "acp.close", new { sessionId = "queue-attach" });
        Assert.False(closed.TryGetProperty("error", out _));
        var gone = await RequestAsync(again, "acp.queue", new { sessionId = "queue-attach", op = "resume" });
        // A closed chat is forgotten by the journal: the op is refused, not applied to a ghost queue.
        Assert.True(gone.TryGetProperty("error", out _));
    }

    /// <summary>
    /// The link drops while a recovered chat's agent starts, and the user presses Retry: the first agent comes up while the second is
    /// still starting, and the window closes it. The queue is the second one's. Model: chat-queue-retry.kdl.
    /// </summary>
    [SkippableFact]
    public async Task TheQueueOfARestartedChat_GoesToTheAgentRetryStarted_NotToTheFirst()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "the next thing", null);
        await using var first = await ConnectAsync();
        await using var second = await ConnectAsync();

        await RetryWhileTheFirstStartsAsync(first, second, command!, conversation);

        await ReadUntilAsync(second, n => Deltas(n).Contains("Echo: the next thing"));
        Assert.Equal(["the next thing"], Sent(second.Notifications));
        Assert.Empty(Sent(first.Notifications));
    }

    /// <summary>The same for the words that tell an agent a replace cut off to go on.</summary>
    [SkippableFact]
    public async Task TheContinuationOfARestartedChat_GoesToTheAgentRetryStarted_NotToTheFirst()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        using var temp = TestTempDir.Create("continuation-retry");
        var conversation = await ConversationAsync(command!);
        Handler.Ledger = Acp.AcpReconnectSurvivalTests.CutOffMidTurn(conversation, temp.Path);
        await using var first = await ConnectAsync();
        await using var second = await ConnectAsync();

        await RetryWhileTheFirstStartsAsync(first, second, command!, conversation);

        Assert.Contains("Continue what you were doing", Continued(second));
        Assert.Null(Continued(first));
    }

    /// <summary>The agent Retry asked for does not start, and the first one comes up after that: the next Retry finds the queue.</summary>
    [SkippableFact]
    public async Task TheQueueOfARestartedChat_WaitsForTheNextRetry_WhenOneWasRefused()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "the next thing", null);
        await using var first = await ConnectAsync();
        await using var second = await ConnectAsync();
        await using var third = await ConnectAsync();
        var (firstStart, secondStart, thirdStart) = (new Gate(), new Gate(), new Gate());
        var one = await AskAsync(first, "refused-first", firstStart, command!, conversation);
        var two = await AskAsync(second, "refused-second", secondStart, command!, conversation);

        secondStart.Release.TrySetException(new InvalidOperationException("Injected start failure"));
        Assert.True((await two).TryGetProperty("error", out _));
        firstStart.Release.TrySetResult();
        Assert.False((await one).TryGetProperty("error", out _));
        Assert.False((await RequestAsync(first, "acp.close", new { sessionId = "refused-first" })).TryGetProperty("error", out _));

        thirdStart.Release.TrySetResult();
        Assert.False((await await AskAsync(third, "refused-third", thirdStart, command!, conversation)).TryGetProperty("error", out _));
        await ReadUntilAsync(third, n => Deltas(n).Contains("Echo: the next thing"));
        Assert.Equal(["the next thing"], Sent(third.Notifications));
        Assert.Empty(Sent(first.Notifications));
    }

    /// <summary>
    /// The first request is held up until the agent Retry started runs and has the queue: it takes nothing back from that later one,
    /// and does not stop it. Model: chat-queue-retry.kdl.
    /// </summary>
    [SkippableFact]
    public async Task TheAgentRetryStarted_IsNotStoppedByTheFirstRequest_WhenThatGoesOnLater()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "/slow 600000", null);
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "the next thing", null);
        await using var conn = await ConnectAsync();
        await using var second = await ConnectAsync();
        var (firstStart, secondStart) = (new Gate(), new Gate());
        var one = await AskAsync(conn, "late-first", firstStart, command!, conversation);
        var two = await AskAsync(second, "late-second", secondStart, command!, conversation);
        secondStart.Release.TrySetResult();
        Assert.False((await two).TryGetProperty("error", out _));
        await ReadUntilAsync(second, n => Deltas(n).Contains("Slow: start"));
        await second.DisposeAsync();
        await WaitUntilUnheldAsync("late-second");

        firstStart.Release.TrySetResult();
        Assert.False((await one).TryGetProperty("error", out _));

        Assert.True(await RunsAsync(conn, "late-second"), "the agent Retry started must run on");
        Assert.Equal(["the next thing"], Handler.QueueForTest.Snapshot("late-second").Items.Select(i => (string?)i["text"]));
    }

    /// <summary>
    /// The first agent is up and has taken what waited before the link drops, and only then is Retry pressed: the second agent takes over
    /// from it. The first is at a prompt of the queue, so the next one still waits with it.
    /// </summary>
    [SkippableFact]
    public async Task TheQueueAFirstAgentHadTaken_GoesToTheAgentRetryStarted_AndTheFirstIsStopped()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await StartFirstWithQueueAsync(command!, conversation, dropLink: true);
        await using var second = await ConnectAsync();

        Assert.False((await RestartAsync(second, "taken-second", command!, conversation)).TryGetProperty("error", out _));

        await ReadUntilAsync(second, n => Deltas(n).Contains("Echo: the next thing"));
        Assert.Equal(["the next thing"], Sent(second.Notifications));
        Assert.False(await RunsAsync(second, "taken-first"), "the first agent must not run on beside the second");
    }

    /// <summary>The same for the continuation, whose turn the first agent had not finished.</summary>
    [SkippableFact]
    public async Task TheContinuationAFirstAgentHadNotFinished_GoesToTheAgentRetryStarted()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        using var temp = TestTempDir.Create("continuation-taken");
        var conversation = await ConversationAsync(command!);
        Handler.Ledger = Acp.AcpReconnectSurvivalTests.CutOffMidTurn(conversation, temp.Path);
        await using (var first = await ConnectAsync())
        {
            // This agent keeps every turn open.
            Assert.False((await RestartAsync(first, "taken-first", command + " --hold-turns", conversation)).TryGetProperty("error", out _));
            await ReadUntilAsync(first, n => n.Any(e => Method(e) == "acp.created"));
            Assert.Contains("Continue what you were doing", Continued(first));
        }
        await WaitUntilUnheldAsync("taken-first");
        await using var second = await ConnectAsync();

        Assert.False((await RestartAsync(second, "taken-second", command!, conversation)).TryGetProperty("error", out _));

        await ReadUntilAsync(second, n => n.Any(e => Method(e) == "acp.created"));
        Assert.Contains("Continue what you were doing", Continued(second));
        Assert.False(await RunsAsync(second, "taken-first"));
    }

    /// <summary>A continuation whose turn ended is done: the agent that takes over is not told again.</summary>
    [SkippableFact]
    public async Task TheContinuationAFirstAgentHadFinished_IsNotSentAgain()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        using var temp = TestTempDir.Create("continuation-finished");
        var conversation = await ConversationAsync(command!);
        Handler.Ledger = Acp.AcpReconnectSurvivalTests.CutOffMidTurn(conversation, temp.Path);
        await using (var first = await ConnectAsync())
        {
            await RestartAsync(first, "taken-first", command!, conversation);
            await ReadUntilAsync(first, n => Deltas(n).Any(d => d.Contains("Continue what you were doing", StringComparison.Ordinal)));
            var answered = first.Notifications.FindIndex(e => Method(e) == "acp.delta"
                && e.GetRawText().Contains("Continue what you were doing", StringComparison.Ordinal));
            await ReadUntilAsync(first, n => n.Skip(answered).Any(e => Method(e) == "acp.idle"));
        }
        await WaitUntilUnheldAsync("taken-first");
        await using var second = await ConnectAsync();

        await RestartAsync(second, "taken-second", command!, conversation);

        await ReadUntilAsync(second, n => n.Any(e => Method(e) == "acp.created"));
        Assert.Null(Continued(second));
    }

    /// <summary>Only the page's link dropped: the first agent is held by the connection that asks again, for the same old chat.</summary>
    [SkippableFact]
    public async Task AFirstAgentTheAskingConnectionHolds_IsTakenOver()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await using var conn = (await StartFirstWithQueueAsync(command!, conversation, dropLink: false))!;

        Assert.False((await RestartAsync(conn, "taken-second", command!, conversation)).TryGetProperty("error", out _));

        await ReadUntilAsync(conn, n => Deltas(n).Contains("Echo: the next thing"));
        Assert.False(await RunsAsync(conn, "taken-first"));
    }

    [SkippableFact]
    public async Task AFirstAgentAnotherWindowHolds_KeepsItsWorkAndItsQueue()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await using var first = (await StartFirstWithQueueAsync(command!, conversation, dropLink: false))!;
        await using var second = await ConnectAsync();

        Assert.False((await RestartAsync(second, "taken-second", command!, conversation)).TryGetProperty("error", out _));

        Assert.True(await RunsAsync(second, "taken-first"));
        Assert.Equal(["the next thing"], Handler.QueueForTest.Snapshot("taken-first").Items.Select(i => (string?)i["text"]));
        Assert.Empty(Handler.QueueForTest.Snapshot("taken-second").Items);
    }

    /// <summary>
    /// The window had the first agent's chat and closed the old one. Much later that agent runs with no window: a resume of its
    /// conversation does not end it, and its queue does not go to a chat that is long closed.
    /// </summary>
    [SkippableFact]
    public async Task ARestartedChatAWindowHad_IsNotTakenBack()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        await using (var first = (await StartFirstWithQueueAsync(command!, conversation, dropLink: false))!)
            Assert.False((await RequestAsync(first, "acp.close", new { sessionId = "old-chat" })).TryGetProperty("error", out _));
        await WaitUntilUnheldAsync("taken-first");
        await using var second = await ConnectAsync();

        Assert.False((await RequestAsync(second, "acp.create", new
        {
            sessionId = "taken-second", command, cwd = AppContext.BaseDirectory, resumeAgentSessionId = conversation, adoptQueueOf = "taken-first",
        })).TryGetProperty("error", out _));

        Assert.True(await RunsAsync(second, "taken-first"));
        Assert.Equal(["the next thing"], Handler.QueueForTest.Snapshot("taken-first").Items.Select(i => (string?)i["text"]));
    }

    /// <summary>The window asks again at once, without a wait for the server to notice that its last connection ended.</summary>
    [SkippableFact]
    public async Task ARetryRightAfterTheLinkDropped_TakesOver()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conversation = await ConversationAsync(command!);
        var first = (await StartFirstWithQueueAsync(command!, conversation, dropLink: false))!;
        await using var second = await ConnectAsync();
        await first.DisposeAsync();

        Assert.False((await RestartAsync(second, "taken-second", command!, conversation)).TryGetProperty("error", out _));

        await ReadUntilAsync(second, n => Deltas(n).Contains("Echo: the next thing"));
        Assert.False(await RunsAsync(second, "taken-first"));
    }

    /// <summary>The agent Retry asked for does not start: what the first had taken waits for the next Retry.</summary>
    [SkippableFact]
    public async Task WhatAFirstAgentHadTaken_WaitsForTheNextRetry_WhenOneWasRefused()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        using var temp = TestTempDir.Create("taken-refused");
        var conversation = await ConversationAsync(command!);
        Handler.Ledger = Acp.AcpReconnectSurvivalTests.CutOffMidTurn(conversation, temp.Path);
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "the next thing", null);
        await using (var first = await ConnectAsync())
        {
            await RestartAsync(first, "taken-first", command + " --hold-turns", conversation);
            await ReadUntilAsync(first, n => n.Any(e => Method(e) == "acp.created"));
        }
        await WaitUntilUnheldAsync("taken-first");
        await using var second = await ConnectAsync();

        Handler.AfterCreateForTest = () => throw new InvalidOperationException("Injected start failure");
        Assert.True((await RestartAsync(second, "taken-second", command!, conversation)).TryGetProperty("error", out _));
        Handler.AfterCreateForTest = null;
        Assert.Equal(["the next thing"], Handler.QueueForTest.Snapshot("old-chat").Items.Select(i => (string?)i["text"]));

        Assert.False((await RestartAsync(second, "taken-third", command!, conversation)).TryGetProperty("error", out _));
        await ReadUntilAsync(second, n => Deltas(n).Contains("Echo: the next thing"));
        Assert.Contains("Continue what you were doing", Continued(second));
    }

    /// <summary>A first agent that restarted "old-chat", is at the queue's first prompt and has "the next thing" waiting behind it.</summary>
    private async Task<Conn?> StartFirstWithQueueAsync(string command, string conversation, bool dropLink)
    {
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "/slow 600000", null);
        await Handler.QueueForTest.ApplyAsync("old-chat", "add", "the next thing", null);
        var first = await ConnectAsync();
        Assert.False((await RestartAsync(first, "taken-first", command, conversation)).TryGetProperty("error", out _));
        await ReadUntilAsync(first, n => Deltas(n).Contains("Slow: start"));
        if (!dropLink) return first;
        await first.DisposeAsync();
        await WaitUntilUnheldAsync("taken-first");
        return null;
    }

    private Task<JsonElement> RestartAsync(Conn conn, string sessionId, string command, string conversation)
        => RequestAsync(conn, "acp.create", new
        {
            sessionId, command, cwd = AppContext.BaseDirectory, resumeAgentSessionId = conversation, adoptQueueOf = "old-chat",
        });

    private async Task<JsonElement?> ListedAsync(Conn conn, string sessionId)
        => (await RequestAsync(conn, "acp.list", new { })).GetProperty("result").GetProperty("sessions").EnumerateArray()
            .Where(e => e.GetProperty("sessionId").GetString() == sessionId).Select(e => (JsonElement?)e).FirstOrDefault();

    private async Task<bool> RunsAsync(Conn conn, string sessionId)
        => await ListedAsync(conn, sessionId) is { } chat && !chat.GetProperty("exited").GetBoolean();

    /// <summary>The daemon lets go of a dropped connection's chats a moment after the drop.</summary>
    private async Task WaitUntilUnheldAsync(string sessionId)
    {
        await using var conn = await ConnectAsync();
        using var timeout = TestTimeouts.HangToken();
        while ((await ListedAsync(conn, sessionId))!.Value.GetProperty("attached").GetBoolean()) await Task.Delay(20, timeout.Token);
    }

    private static string? Continued(Conn conn) => conn.Notifications.Last(e => Method(e) == "acp.created")
        .GetProperty("params").TryGetProperty("continued", out var c) ? c.GetString() : null;

    /// <summary>A conversation the mock agent can load again: its id at the agent.</summary>
    private async Task<string> ConversationAsync(string command)
    {
        await using var source = await CreateChatAsync("retry-source", command);
        await RequestAsync(source, "acp.input", new { sessionId = "retry-source", content = "history" });
        await ReadUntilAsync(source, n => n.Any(e => Method(e) == "acp.idle"));
        var list = await RequestAsync(source, "acp.list", new { });
        return list.GetProperty("result").GetProperty("sessions").EnumerateArray()
            .First(e => e.GetProperty("sessionId").GetString() == "retry-source").GetProperty("agentSessionId").GetString()!;
    }

    /// <summary>
    /// Two creates that restart "old-chat": both are asked for before either agent starts, the first is up before the second starts,
    /// and the window closes it.
    /// </summary>
    private async Task RetryWhileTheFirstStartsAsync(Conn first, Conn second, string command, string conversation)
    {
        var (firstStart, secondStart) = (new Gate(), new Gate());
        try
        {
            var one = await AskAsync(first, "retry-first", firstStart, command, conversation);
            var two = await AskAsync(second, "retry-second", secondStart, command, conversation);

            firstStart.Release.TrySetResult();
            Assert.False((await one).TryGetProperty("error", out _));
            await ReadUntilAsync(first, n => n.Any(e => Method(e) == "acp.created"));
            // Answered on the chat's own chain, so after everything its create does.
            Assert.False((await RequestAsync(first, "acp.close", new { sessionId = "retry-first" })).TryGetProperty("error", out _));

            secondStart.Release.TrySetResult();
            Assert.False((await two).TryGetProperty("error", out _));
            await ReadUntilAsync(second, n => n.Any(e => Method(e) == "acp.created"));
        }
        finally
        {
            Handler.CreateReservedForTest = null;
            firstStart.Release.TrySetResult();
            secondStart.Release.TrySetResult();
        }
    }

    /// <summary>Asks for an agent that restarts "old-chat", and returns once it is about to start; it waits there for the gate.</summary>
    private async Task<Task<JsonElement>> AskAsync(Conn conn, string sessionId, Gate gate, string command, string conversation)
    {
        Handler.CreateReservedForTest = () =>
        {
            gate.Entered.TrySetResult();
            return gate.Release.Task.WaitAsync(TestTimeouts.Hang);
        };
        var create = RequestAsync(conn, "acp.create", new
        {
            sessionId, command, cwd = AppContext.BaseDirectory, resumeAgentSessionId = conversation, adoptQueueOf = "old-chat",
        });
        await gate.Entered.Task.WaitAsync(TestTimeouts.Hang);
        return create;
    }

    private sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            if (!p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script}";
    }
}
