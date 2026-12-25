using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// <c>acp.watch</c>: a second window (the paired phone, through the web host) sees an <c>/acp</c> chat live without
/// taking it from the window that holds it — the conversation so far, then each notification — and acts in it as the
/// user. Against the real handler and a real (mock) agent process, like <see cref="AcpReconnectSurvivalTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class AcpWatchTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9161);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private sealed class Conn : IAsyncDisposable
    {
        public required Stream Stream { get; init; }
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

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));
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

    private static bool IsProgress(JsonElement e) => e.TryGetProperty("method", out var m) && m.GetString() == "$/progress";

    private static bool Is(JsonElement e, string method) =>
        e.TryGetProperty("method", out var m) && m.GetString() == method;

    /// <summary>The inner notification of an <c>acp.watchEvent</c>, or default.</summary>
    private static JsonElement Inner(JsonElement e) =>
        Is(e, "acp.watchEvent") ? e.GetProperty("params").GetProperty("event") : default;

    private static string Text(JsonElement notifications) => notifications.GetRawText();

    /// <summary>Reads until a notification matches (kept in <see cref="Conn.Notifications"/>), bounded.</summary>
    private static async Task<JsonElement> ReadUntilAsync(Conn conn, Func<JsonElement, bool> match)
    {
        foreach (var e in conn.Notifications)
            if (match(e)) return e;
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (!el.TryGetProperty("method", out _) || IsProgress(el)) continue;
            conn.Notifications.Add(el);
            if (match(el)) return el;
        }
    }

    /// <summary>Reads until something matching <paramref name="then"/> came AFTER the first match of <paramref name="first"/>.</summary>
    private static Task ReadUntilAfterAsync(Conn conn, Func<JsonElement, bool> first, Func<JsonElement, bool> then) =>
        ReadUntilAsync(conn, _ => conn.Notifications.SkipWhile(n => !first(n)).Any(then));

    private string? HolderOf(string chatId)
    {
        var journal = GetPrivate<AgentSessionJournal>(GetPrivate<AcpRpcHandler>(_server, "_acpHandler"), "_journal");
        Assert.True(journal.TryGet(chatId, out var entry));
        return entry.OwnerClientId;
    }

    private async Task<JsonElement> ListedAsync(Conn conn, string chatId) =>
        (await RequestAsync(conn, "acp.list")).GetProperty("result").GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetString() == chatId);

    private static bool WatchedIs(JsonElement e, string method, string? contains = null) =>
        Inner(e) is { ValueKind: JsonValueKind.Object } inner && Is(inner, method)
        && (contains is null || inner.GetRawText().Contains(contains, StringComparison.Ordinal));

    private static T GetPrivate<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version", RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return null;
            if (!p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script}";
    }

    private async Task<(Conn Owner, string ChatId)> StartChatAsync(string chatId)
    {
        var command = MockAcpCommand()!;
        var owner = await ConnectAsync();
        var created = await RequestAsync(owner, "acp.create", new { sessionId = chatId, command, cwd = AppContext.BaseDirectory });
        Assert.False(created.TryGetProperty("error", out _), created.GetRawText());
        await ReadUntilAsync(owner, e => Is(e, "acp.configOptions"));
        await RequestAsync(owner, "acp.input", new { sessionId = chatId, content = "first" });
        await ReadUntilAsync(owner, e => Is(e, "acp.idle"));
        return (owner, chatId);
    }

    /// <summary>
    /// A prompt the daemon's queue hands over is a prompt like any other: the phone is told of it. It used to reach only
    /// the window holding the chat (<c>sent</c> on <c>acp.queue</c>), and the phone saw an answer with no question.
    /// </summary>
    [SkippableFact]
    public async Task AWatcherIsToldOfAPromptTheQueueSends()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-queued");
        await using var holder = owner;
        await using var phone = await ConnectAsync();
        await RequestAsync(phone, "acp.watch", new { sessionId = chatId, window = true, remote = true });

        await RequestAsync(owner, "acp.input", new { sessionId = chatId, content = "/slow 300" });
        var queued = await RequestAsync(owner, "acp.queue", new { sessionId = chatId, op = "add", text = "asked from the queue" });
        Assert.False(queued.TryGetProperty("error", out _), queued.GetRawText());

        var prompted = Inner(await ReadUntilAsync(phone, e => WatchedIs(e, "acp.prompted", "asked from the queue")));
        // The holder has shown it from `sent`, and passes over a prompt that names no composer.
        Assert.False(prompted.GetProperty("params").TryGetProperty("promptId", out _));
        await ReadUntilAfterAsync(phone, e => WatchedIs(e, "acp.delta", "asked from the queue"), e => WatchedIs(e, "acp.idle"));
        // Once, and ahead of its answer.
        Assert.Single(phone.Notifications, e => TellsPrompt(e, "asked from the queue"));
        Assert.True(phone.Notifications.FindIndex(e => TellsPrompt(e, "asked from the queue"))
            < phone.Notifications.FindIndex(e => WatchedIs(e, "acp.delta", "asked from the queue")));
    }

    [SkippableFact]
    public async Task AWatcherSeesTheConversationSoFar_ThenLive_AndTheHolderKeepsTheChat()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-live");
        await using var holder = owner;
        var held = HolderOf(chatId);
        Assert.NotNull(held);
        await using var phone = await ConnectAsync();

        var watched = await RequestAsync(phone, "acp.watch", new { sessionId = chatId, window = true, remote = true });
        var result = watched.GetProperty("result");
        var watchId = result.GetProperty("watchId").GetString();
        Assert.False(string.IsNullOrEmpty(watchId));
        Assert.Equal(chatId, result.GetProperty("sessionId").GetString());

        // The replay: the earlier answer, then the statement of what is live.
        await ReadUntilAsync(phone, e => WatchedIs(e, "acp.delta", "Echo: first"));
        var statement = await ReadUntilAsync(phone, e => WatchedIs(e, "acp.attached"));
        Assert.Equal(watchId, statement.GetProperty("params").GetProperty("watchId").GetString());
        Assert.Equal(chatId, statement.GetProperty("params").GetProperty("chatId").GetString());
        Assert.False(Inner(statement).GetProperty("params").GetProperty("busy").GetBoolean());

        // Live: the holder's next prompt reaches both, and the holder still holds it.
        await RequestAsync(owner, "acp.input", new { sessionId = chatId, content = "second" });
        await ReadUntilAsync(owner, e => Is(e, "acp.delta") && Text(e).Contains("Echo: second"));
        await ReadUntilAsync(phone, e => WatchedIs(e, "acp.delta", "Echo: second"));
        await ReadUntilAsync(phone, e => WatchedIs(e, "acp.prompted", "second"));

        // The SAME holder, not merely some holder: the phone's own id there would be the chat taken.
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        Assert.Equal(held, HolderOf(chatId));
        Assert.Equal(1, handler.WatchCountForTest);

        // The phone's own listing says what it needs without opening one. Read once the turn is over: the agent's last
        // text is not its end (the prompt's result is), and between the two the chat is, truly, still busy.
        await ReadUntilAfterAsync(phone, e => WatchedIs(e, "acp.delta", "Echo: second"), e => WatchedIs(e, "acp.idle"));
        var row = await ListedAsync(phone, chatId);
        Assert.False(row.GetProperty("busy").GetBoolean());
        Assert.Equal(0, row.GetProperty("waiting").GetInt32());

        // Unwatched: nothing more, and the watch is gone.
        var unwatched = await RequestAsync(phone, "acp.unwatch", new { watchId });
        Assert.True(unwatched.GetProperty("result").GetProperty("unwatched").GetBoolean());
        Assert.Equal(0, handler.WatchCountForTest);
    }

    /// <summary>
    /// The turn is held open on a question, so every step below happens at a known point of it, however the machine is
    /// loaded: a phone that looks, acts and leaves in the middle of the holder's turn never becomes its holder, and
    /// the listing says busy until the turn ends and not after.
    /// </summary>
    [SkippableFact]
    public async Task APhoneLookingInMidTurn_NeverTakesTheChat_AndTheListingFollowsTheTurn()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-mid-turn");
        await using var holder = owner;
        var held = HolderOf(chatId);
        Assert.NotNull(held);

        // The holder's turn, open until its question is answered.
        await RequestAsync(owner, "acp.input", new { sessionId = chatId, content = "/permission" });
        var asked = await ReadUntilAsync(owner, e => Is(e, "acp.permissionRequest"));
        using var question = JsonDocument.Parse(asked.GetProperty("params").GetProperty("request").GetString()!);
        var requestId = question.RootElement.GetProperty("requestId").GetString();

        // One phone looks and goes; another looks and stays.
        await using (var passing = await ConnectAsync())
        {
            await RequestAsync(passing, "acp.watch", new { sessionId = chatId, window = true, remote = true });
            Assert.Equal(held, HolderOf(chatId));
            await ReadUntilAsync(passing, e => WatchedIs(e, "acp.attached"));
        }
        await using var phone = await ConnectAsync();
        await RequestAsync(phone, "acp.watch", new { sessionId = chatId, window = true, remote = true });
        Assert.Equal(held, HolderOf(chatId));
        var statement = await ReadUntilAsync(phone, e => WatchedIs(e, "acp.attached"));
        Assert.True(Inner(statement).GetProperty("params").GetProperty("busy").GetBoolean());
        Assert.Equal(held, HolderOf(chatId));

        var during = await ListedAsync(phone, chatId);
        Assert.True(during.GetProperty("busy").GetBoolean());
        Assert.Equal(1, during.GetProperty("waiting").GetInt32());
        Assert.True(during.GetProperty("attached").GetBoolean());

        // Acting in it does not take it either, and the holder hears the turn through to its end.
        var answer = await RequestAsync(phone, "acp.permissionResponse",
            new { sessionId = chatId, requestId, optionId = "allow", window = true, remote = true });
        Assert.False(answer.TryGetProperty("error", out _), answer.GetRawText());
        await ReadUntilAfterAsync(owner, e => Is(e, "acp.delta") && Text(e).Contains("PERMISSION: "), e => Is(e, "acp.idle"));
        Assert.Equal(held, HolderOf(chatId));

        var after = await ListedAsync(phone, chatId);
        Assert.False(after.GetProperty("busy").GetBoolean());
        Assert.Equal(0, after.GetProperty("waiting").GetInt32());
    }

    private static bool TellsPrompt(JsonElement e, string text) =>
        WatchedIs(e, "acp.prompted", text) || WatchedIs(e, "acp.update", text) && Text(e).Contains("user_message_chunk", StringComparison.Ordinal);

    /// <summary>
    /// A phone that starts watching at the moment a prompt goes out hears it once: from its replay or live, never both
    /// (a prompt shown twice) and never neither. Forced: the watch is registered from inside the sending of the prompt,
    /// after the transcript took it and before the agent is handed it. A phone already watching hears it once too, and
    /// ahead of the answer.
    /// </summary>
    [SkippableFact]
    public async Task APhoneThatStartsWatchingAsAPromptGoesOut_HearsItOnce_AndBeforeTheAnswer()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-at-prompt");
        await using var holder = owner;
        await using var early = await ConnectAsync();
        await RequestAsync(early, "acp.watch", new { sessionId = chatId, window = true, remote = true });
        await using var late = await ConnectAsync();

        // Subscribed after the daemon's own handler, so it runs once the prompt is recorded.
        var acp = GetPrivate<BeagleTerm.Acp.AcpService>(GetPrivate<AcpRpcHandler>(_server, "_acpHandler"), "_acp");
        Task? watching = null;
        void WatchNow(string sid, string text)
        {
            watching = Task.Run(() => RequestAsync(late, "acp.watch", new { sessionId = chatId, window = true, remote = true }));
            watching.Wait(TestTimeouts.Hang);
        }
        acp.PromptSent += WatchNow;
        try { await RequestAsync(owner, "acp.input", new { sessionId = chatId, content = "asked once" }); }
        finally { acp.PromptSent -= WatchNow; }
        Assert.NotNull(watching);
        await watching;

        foreach (var phone in new[] { early, late })
        {
            await ReadUntilAfterAsync(phone, e => WatchedIs(e, "acp.delta", "Echo: asked once"), e => WatchedIs(e, "acp.idle"));
            Assert.Single(phone.Notifications, e => TellsPrompt(e, "asked once"));
            var told = phone.Notifications.FindIndex(e => TellsPrompt(e, "asked once"));
            var answered = phone.Notifications.FindIndex(e => WatchedIs(e, "acp.delta", "Echo: asked once"));
            Assert.True(told < answered, "the answer came before the prompt it answers");
        }
    }

    [SkippableFact]
    public async Task AWatchingWindowPromptsAndAnswers_AsTheUser_AndTheHolderIsTold()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-act");
        await using var holder = owner;
        await using var phone = await ConnectAsync();
        await RequestAsync(phone, "acp.watch", new { sessionId = chatId, window = true, remote = true });
        await ReadUntilAsync(phone, e => WatchedIs(e, "acp.attached"));

        // A prompt from the phone: the holder is told it, with the phone's id, so it shows the user's message.
        var input = await RequestAsync(phone, "acp.input",
            new { sessionId = chatId, content = "/permission", promptId = "p-phone-1", window = true, remote = true });
        Assert.False(input.TryGetProperty("error", out _), input.GetRawText());
        // (The holder's own earlier prompt was announced too, without an id; it is not this one.)
        var prompted = await ReadUntilAsync(owner, e => Is(e, "acp.prompted") && e.GetRawText().Contains("p-phone-1", StringComparison.Ordinal));
        Assert.Equal("p-phone-1", prompted.GetProperty("params").GetProperty("promptId").GetString());
        Assert.Equal("/permission", prompted.GetProperty("params").GetProperty("content").GetString());

        // The agent asks; both see it; the phone answers; the holder is told to put its card away.
        var asked = await ReadUntilAsync(owner, e => Is(e, "acp.permissionRequest"));
        await ReadUntilAsync(phone, e => WatchedIs(e, "acp.permissionRequest"));
        var requestId = JsonDocument.Parse(asked.GetProperty("params").GetProperty("request").GetString()!)
            .RootElement.GetProperty("requestId").GetString();
        var answer = await RequestAsync(phone, "acp.permissionResponse",
            new { sessionId = chatId, requestId, optionId = "allow", window = true, remote = true });
        Assert.False(answer.TryGetProperty("error", out _), answer.GetRawText());
        var resolved = await ReadUntilAsync(owner, e => Is(e, "acp.permissionResolved"));
        Assert.Equal(requestId, resolved.GetProperty("params").GetProperty("requestId").GetString());
        await ReadUntilAsync(owner, e => Is(e, "acp.delta") && Text(e).Contains("PERMISSION: "));
        await ReadUntilAsync(phone, e => WatchedIs(e, "acp.permissionResolved"));

        // Its reply was lost on the way, so it sends the prompt again: the host has it, and the agent is not given it twice.
        // The idle AFTER this turn's answer: the chat's first prompt left one too, and that one says nothing about this turn.
        await ReadUntilAfterAsync(owner, e => Is(e, "acp.delta") && Text(e).Contains("PERMISSION: "), e => Is(e, "acp.idle"));
        var again = await RequestAsync(phone, "acp.input",
            new { sessionId = chatId, content = "/permission", promptId = "p-phone-1", window = true, remote = true });
        Assert.True(again.GetProperty("result").GetProperty("already").GetBoolean(), again.GetRawText());
        Assert.False(again.GetProperty("result").GetProperty("busy").GetBoolean());

        // And a phone that comes back reads the prompt's id in the record.
        await using var back = await ConnectAsync();
        await RequestAsync(back, "acp.watch", new { sessionId = chatId, window = true, remote = true });
        var recorded = await ReadUntilAsync(back, e => WatchedIs(e, "acp.update", "p-phone-1"));
        Assert.Equal("p-phone-1", Inner(recorded).GetProperty("params").GetProperty("promptId").GetString());
        await ReadUntilAsync(back, e => WatchedIs(e, "acp.attached"));
        Assert.Single(back.Notifications, e => WatchedIs(e, "acp.update", "p-phone-1"));
    }

    [SkippableFact]
    public async Task AClientThatNeitherHoldsNorWatchesAsAWindow_IsRefused_AndADroppedWatcherIsForgotten()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-refuse");
        await using var holder = owner;

        await using (var stranger = await ConnectAsync())
        {
            var refused = await RequestAsync(stranger, "acp.input", new { sessionId = chatId, content = "hi" });
            Assert.True(refused.TryGetProperty("error", out _), refused.GetRawText());
        }

        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var phone = await ConnectAsync();
        await RequestAsync(phone, "acp.watch", new { sessionId = chatId, window = true, remote = true });
        Assert.Equal(1, handler.WatchCountForTest);
        await phone.DisposeAsync();
        using var timeout = TestTimeouts.HangToken();
        while (handler.WatchCountForTest != 0) await Task.Delay(20, timeout.Token);
    }

    [SkippableFact]
    public async Task ACreateNamesAProjectOrAnEndedChat_NeverARunningOne()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        var (owner, chatId) = await StartChatAsync("watch-create");
        await using var holder = owner;
        await using var phone = await ConnectAsync();

        var running = await RequestAsync(phone, "acp.create", new { sessionId = "resume-1", resumeOf = chatId, unheld = true, window = true, remote = true });
        Assert.Equal("running", running.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var unknown = await RequestAsync(phone, "acp.create", new { sessionId = "proj-1", project = "origin:nowhere", command = "codex", unheld = true, window = true, remote = true });
        Assert.True(unknown.TryGetProperty("error", out _), unknown.GetRawText());

        var notAnAgent = await RequestAsync(phone, "acp.create", new { sessionId = "proj-2", project = "origin:nowhere", command = "node evil.js", unheld = true, window = true, remote = true });
        Assert.Equal("bad-agent", notAnAgent.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var both = await RequestAsync(phone, "acp.create", new { sessionId = "proj-3", project = "origin:x", resumeOf = chatId, window = true, remote = true });
        Assert.Equal("bad-request", both.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [SkippableFact]
    public async Task AWatchingWindowReadsAndStopsTheChatsOwnTerminals_AndNoOthers()
    {
        Skip.If(MockAcpCommand() is null, "Node or a space-free mock-acp.js path is unavailable");
        Skip.If(OperatingSystem.IsWindows(), "The command here is a POSIX one");
        var (owner, chatId) = await StartChatAsync("watch-term");
        await using var holder = owner;
        // A session for the terminal to run in.
        var sm = await RequestAsync(owner, "sm.connect", new { connectionKind = "local", sessionKey = $"acp-watch-term-{Guid.NewGuid():N}" });
        Assert.False(sm.TryGetProperty("error", out _), sm.GetRawText());
        await using var phone = await ConnectAsync();
        await RequestAsync(phone, "acp.watch", new { sessionId = chatId, window = true, remote = true });

        await RequestAsync(owner, "acp.input", new
        {
            sessionId = chatId, content = """/term {"command":"sh","args":["-c","echo phone-sees-this; sleep 600"]}""",
        });
        var asked = await ReadUntilAsync(owner, e => Is(e, "acp.permissionRequest"));
        using var question = JsonDocument.Parse(asked.GetProperty("params").GetProperty("request").GetString()!);
        await RequestAsync(phone, "acp.permissionResponse", new
        {
            sessionId = chatId, requestId = question.RootElement.GetProperty("requestId").GetString(),
            optionId = "allow-once", window = true, remote = true,
        });

        // The phone hears of it, though it never attached anything, and reads its screen.
        var started = await ReadUntilAsync(phone, e => WatchedIs(e, "acp.terminal", "running"));
        var terminalId = Inner(started).GetProperty("params").GetProperty("terminalId").GetString();
        JsonElement read;
        using (var timeout = TestTimeouts.HangToken())
            do
            {
                timeout.Token.ThrowIfCancellationRequested();
                read = (await RequestAsync(phone, "acp.terminalRead", new { sessionId = chatId, terminalId })).GetProperty("result");
                await Task.Delay(50);
            }
            while (!read.GetRawText().Contains("phone-sees-this", StringComparison.Ordinal));
        Assert.Equal("running", read.GetProperty("state").GetString());

        // By chat and terminal together: another chat's id, or any process that is not this chat's, reads nothing.
        var otherChat = await RequestAsync(phone, "acp.terminalRead", new { sessionId = "another-chat", terminalId });
        Assert.Equal("terminal-gone", otherChat.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        var otherProcess = await RequestAsync(phone, "acp.terminalRead", new { sessionId = chatId, terminalId = "not-a-terminal" });
        Assert.True(otherProcess.TryGetProperty("error", out _));

        // Listed as working while the command runs.
        var list = await RequestAsync(phone, "acp.list");
        Assert.True(list.GetProperty("result").GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetString() == chatId).GetProperty("busy").GetBoolean());

        // A client that neither holds nor watches it may not stop it; the watching window may.
        await using (var stranger = await ConnectAsync())
            Assert.True((await RequestAsync(stranger, "acp.terminalKill", new { sessionId = chatId, terminalId })).TryGetProperty("error", out _));
        var stopped = await RequestAsync(phone, "acp.terminalKill", new { sessionId = chatId, terminalId, window = true, remote = true });
        Assert.False(stopped.TryGetProperty("error", out _), stopped.GetRawText());
        var ended = await ReadUntilAsync(phone, e => WatchedIs(e, "acp.terminal", "exited"));
        Assert.Contains("phone-sees-this", Inner(ended).GetProperty("params").GetProperty("screen").GetString());
        await ReadUntilAsync(owner, e => Is(e, "acp.idle") && owner.Notifications.Any(n => n.GetRawText().Contains("TERMINAL: exit=", StringComparison.Ordinal)));
    }
}
