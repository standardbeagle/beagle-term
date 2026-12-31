using System.Text;
using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// A <c>/claude</c> chat hands over to a terminal and comes back (design §4.5, D8) end to end: an in-process daemon, the
/// real <c>process.handover</c> handler, and the mock Claude CLI behind a <c>claude</c> wrapper — over pipes for the chat
/// (stream-json) and in a PTY for the terminal, where the mock runs a line-mode interactive stand-in. Unix only; skips
/// rather than lies when node is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClaudeTerminalHandoverIntegrationTests : IDisposable
{
    private readonly TestTempDir _binTemp = TestTempDir.Create("claude-hand");
    private string _bin => _binTemp.Path;

    public void Dispose()
    {
        _binTemp.Dispose();
    }

    private static readonly string[] StreamArgs =
        ["--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--permission-prompt-tool", "stdio"];

    private string? FakeClaude()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh")) return null;
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "playwright", "fixtures", "mock-claude.js"));
        if (!File.Exists(script)) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            });
            if (p is null || !p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        Directory.CreateDirectory(_bin);
        var claude = Path.Combine(_bin, "claude");
        File.WriteAllText(claude, $"#!/bin/sh\nexec node '{script}' \"$@\"\n");
        File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return claude;
    }

    private static string? Method(JsonElement e) => e.TryGetProperty("method", out var m) ? m.GetString() : null;
    private static JsonElement Params(JsonElement e) => e.GetProperty("params");

    private static JsonElement Ok(JsonElement reply, string what)
    {
        Assert.False(reply.TryGetProperty("error", out var error), $"{what}: {error}");
        return reply.GetProperty("result");
    }

    /// <summary>The refusal's <c>data.reason</c>, asserting it is a refusal.</summary>
    private static string? Refused(JsonElement reply, string what)
    {
        Assert.True(reply.TryGetProperty("error", out var error), $"{what} should have been refused");
        return error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("reason", out var reason) ? reason.GetString() : null;
    }

    private static async Task<string> ConnectAsync(DaemonWireClient client)
    {
        var sm = Ok(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect");
        return sm.GetProperty("sessionManagerId").GetString()!;
    }

    private static string Decode(JsonElement p) =>
        p.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetString(Convert.FromBase64String(d.GetString()!)) : "";

    private static string Output(DaemonWireClient client, string pid) => string.Concat(client.Notifications()
        .Where(e => Method(e) == "process.output" && Params(e).GetProperty("processId").GetString() == pid)
        .Select(e => Decode(Params(e))));

    private static async Task<string> SpawnChatAsync(DaemonWireClient client, string sm, string claude, string[]? extra = null)
    {
        var spawn = Ok(await client.RequestAsync("process.spawn", new
        {
            sessionManagerId = sm, command = claude, args = StreamArgs.Concat(extra ?? []).ToArray(), usePty = false, cols = 80, rows = 24,
        }), "process.spawn");
        var pid = spawn.GetProperty("processId").GetString()!;
        await GreetAsync(client, pid);
        // The CLI names its conversation with the first prompt, never before it.
        await SendPromptAsync(client, pid, "hello");
        await TurnDoneAsync(client, pid, 1);
        return pid;
    }

    /// <summary>What a window does with a chat it opened: ask the CLI to <c>initialize</c>, and wait for its answer.</summary>
    private static async Task GreetAsync(DaemonWireClient client, string pid)
    {
        const string hello = """{"type":"control_request","request_id":"hello","request":{"subtype":"initialize"}}""";
        Ok(await client.RequestAsync("process.input", new
        {
            processId = pid, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(hello + "\n")),
        }), "process.input initialize");
        await UntilAsync(() => Output(client, pid).Contains("\"control_response\""), "the CLI's answer to initialize");
    }

    /// <summary>The end of the chat's <paramref name="ordinal"/>th turn. The answer is not it: the result line after it is.</summary>
    private static Task TurnDoneAsync(DaemonWireClient client, string pid, long ordinal) =>
        client.WaitForNotificationAsync("process.turn", match: e => Params(e).GetProperty("processId").GetString() == pid
            && Params(e).GetProperty("completedOrdinal").GetInt64() >= ordinal);

    /// <summary>The conversation id the CLI's init named. The end of the turn is told on its own, and the output that holds the init
    /// line can reach the client after it.</summary>
    private static async Task<string> SessionOfAsync(DaemonWireClient client, string pid)
    {
        string? init = null;
        // Only whole lines: the last piece may still be on its way.
        await UntilAsync(() => (init = Output(client, pid).Split('\n')[..^1].FirstOrDefault(l => l.Contains("\"init\""))) is not null, "the CLI's init line");
        using var doc = JsonDocument.Parse(init!);
        return doc.RootElement.GetProperty("session_id").GetString()!;
    }

    private static async Task SendPromptAsync(DaemonWireClient client, string pid, string text)
    {
        var line = JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } }) + "\n";
        Ok(await client.RequestAsync("process.input", new
        {
            processId = pid, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(line)), turnStart = true,
        }), "process.input");
    }

    private static async Task TypeAsync(DaemonWireClient client, string pid, string text) =>
        Ok(await client.RequestAsync("process.input", new
        {
            processId = pid, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        }), "process.input (terminal)");

    private static async Task<JsonElement> QueueAsync(DaemonWireClient client, string pid, string op, string? text = null)
        => Ok(await client.RequestAsync("process.queue", new { processId = pid, op, text }), $"process.queue {op}");

    private static Task<JsonElement> HandoverAsync(DaemonWireClient client, string pid, string to, bool confirmStop = false)
        => client.RequestAsync("process.handover", new { processId = pid, to, confirmStop, cols = 100, rows = 30 });

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var timeout = TestTimeouts.HangToken();
        while (!condition())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(20, CancellationToken.None);
        }
    }

    private static string? Paused(JsonElement queue) =>
        queue.GetProperty("paused").ValueKind == JsonValueKind.String ? queue.GetProperty("paused").GetString() : null;

    private static bool HandoverSaid(DaemonWireClient client, string chatId, string state) => client.Notifications().Any(e =>
        Method(e) == "process.handover" && Params(e).GetProperty("processId").GetString() == chatId
        && Params(e).GetProperty("handover") is { ValueKind: JsonValueKind.Object } h && h.GetProperty("state").GetString() == state);

    /// <summary>Hands the chat over and attaches the terminal; returns the terminal's process id.</summary>
    private static async Task<string> ToTerminalAsync(DaemonWireClient client, string chat, string sm, bool confirmStop = false)
    {
        var reply = Ok(await HandoverAsync(client, chat, "terminal", confirmStop), "process.handover terminal");
        var handover = reply.GetProperty("handover");
        Assert.Equal("terminal", handover.GetProperty("state").GetString());
        Assert.False(handover.GetProperty("canReturn").GetBoolean(), "no Back to chat while the terminal lives");
        var terminal = handover.GetProperty("terminalProcessId").GetString()!;
        Ok(await client.RequestAsync("process.attach", new { processId = terminal, sessionManagerId = sm }), "process.attach terminal");
        await UntilAsync(() => Output(client, terminal).Contains("Mock Claude interactive"), "the terminal's claude");
        return terminal;
    }

    [SkippableFact]
    public async Task HandsOverToATerminal_ThatResumesTheConversation_AndBackToChat_ResumesItOverStreamJson()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var chat = await SpawnChatAsync(client, sm, claude!);
            var session = await SessionOfAsync(client, chat);
            await SendPromptAsync(client, chat, "before the terminal");
            await UntilAsync(() => Output(client, chat).Contains("Echo: before the terminal"), "the first answer");
            // Until the turn's end a handover is refused as mid-turn.
            await TurnDoneAsync(client, chat, 2);

            var terminal = await ToTerminalAsync(client, chat, sm);
            // The chat's CLI is gone; the terminal resumes the chat's conversation, interactively.
            var ended = await client.WaitForNotificationAsync("process.exited", match: e => Params(e).GetProperty("processId").GetString() == chat);
            Assert.True(Params(ended).GetProperty("handedOver").GetBoolean()); // every window is told, not only the one that asked
            Assert.Contains($"conversation {session} (resumed)", Output(client, terminal));
            Assert.True(HandoverSaid(client, chat, "terminal"), "every window is told");

            // Back to chat waits for the terminal.
            Assert.Equal("terminal-running", Refused(await HandoverAsync(client, chat, "chat"), "Back to chat while the terminal lives"));

            await TypeAsync(client, terminal, "/rewind\r");
            await UntilAsync(() => Output(client, terminal).Contains("Rewound"), "the terminal's /rewind");
            await TypeAsync(client, terminal, "/exit\r");
            await UntilAsync(() => HandoverSaid(client, chat, "terminal-exited"), "the terminal's exit to be announced");

            // The transcript of the chat says where it is, whoever asks.
            var transcript = Ok(await client.RequestAsync("process.transcript", new { processId = chat }), "process.transcript");
            Assert.True(transcript.GetProperty("handover").GetProperty("canReturn").GetBoolean());

            var back = Ok(await HandoverAsync(client, chat, "chat"), "Back to chat");
            var resumed = back.GetProperty("chatProcessId").GetString()!;
            Assert.NotEqual(chat, resumed);
            Ok(await client.RequestAsync("process.attach", new { processId = resumed, sessionManagerId = sm }), "process.attach chat");

            // The new chat's stream begins with the old conversation and the handover's mark, then its own init: the same conversation.
            await UntilAsync(() => Output(client, resumed).Contains("beagleterm_handover"), "the replayed transcript");
            await UntilAsync(() => Output(client, resumed).Contains($"Resumed session: {session}"), "the resumed CLI");
            var replay = Output(client, resumed);
            Assert.True(replay.IndexOf("Echo: before the terminal", StringComparison.Ordinal) < replay.IndexOf("beagleterm_handover", StringComparison.Ordinal));
            await SendPromptAsync(client, resumed, "after the terminal");
            await UntilAsync(() => Output(client, resumed).Contains("Echo: after the terminal"), "the conversation going on");
            Assert.Equal(0, server.ProcessHandlerForTests.TerminalHandoversForTest.Count);
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task MidTurn_IsRefused_UnlessTheUserConfirmedTheStop_WhichInterruptsAndWaits()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var chat = await SpawnChatAsync(client, sm, claude!);
            await SendPromptAsync(client, chat, "/hang");
            await UntilAsync(() => Output(client, chat).Contains("Working on it"), "the running turn");

            Assert.Equal("turn-running", Refused(await HandoverAsync(client, chat, "terminal"), "a handover mid-turn"));
            Assert.Equal(0, server.ProcessHandlerForTests.TerminalHandoversForTest.Count);
            Assert.DoesNotContain("\"interrupted\"", Output(client, chat));

            // Confirmed: the turn is interrupted, its end awaited, and only then is the chat handed over.
            var terminal = await ToTerminalAsync(client, chat, sm, confirmStop: true);
            Assert.Contains("\"interrupted\"", Output(client, chat));
            Assert.NotNull(terminal);
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task TheConversationRunsInOnePlaceOnly()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var chat = await SpawnChatAsync(client, sm, claude!);
            var session = await SessionOfAsync(client, chat);
            var terminal = await ToTerminalAsync(client, chat, sm);

            // No second handover, no Back to chat, and no other /claude --resume of the same conversation meanwhile.
            Assert.Equal("not-handed-over", Refused(await HandoverAsync(client, "nope", "chat"), "Back to chat of nothing"));
            var again = await HandoverAsync(client, chat, "terminal");
            Assert.True(again.TryGetProperty("error", out _), "a second handover");
            Assert.Equal("terminal-running", Refused(await HandoverAsync(client, chat, "chat"), "Back to chat"));
            var resume = await client.RequestAsync("process.spawn", new
            {
                sessionManagerId = sm, command = claude, args = StreamArgs.Concat(["--resume", session]).ToArray(), usePty = false, cols = 80, rows = 24,
            });
            Assert.Equal("conversation-in-terminal", Refused(resume, "a second chat resuming the conversation"));

            await TypeAsync(client, terminal, "/exit\r");
            await UntilAsync(() => HandoverSaid(client, chat, "terminal-exited"), "the terminal's exit");
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task TheQueueIsHeldInTheTerminal_AndBackToChatTakesItOver()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var chat = await SpawnChatAsync(client, sm, claude!);
            var terminal = await ToTerminalAsync(client, chat, sm);

            var queued = await QueueAsync(client, chat, "add", "held for later");
            Assert.Equal("held for later", queued.GetProperty("queue").GetProperty("items")[0].GetProperty("text").GetString());
            Assert.Contains("terminal", Paused(queued.GetProperty("queue")) ?? "");
            var sendNow = await client.RequestAsync("process.queue", new { processId = chat, op = "interrupt", text = "now" });
            Assert.True(sendNow.TryGetProperty("error", out _), "nothing is sent into a conversation that is in a terminal");

            await TypeAsync(client, terminal, "/exit\r");
            await UntilAsync(() => HandoverSaid(client, chat, "terminal-exited"), "the terminal's exit");
            var back = Ok(await HandoverAsync(client, chat, "chat"), "Back to chat");
            var resumed = back.GetProperty("chatProcessId").GetString()!;
            Ok(await client.RequestAsync("process.attach", new { processId = resumed, sessionManagerId = sm }), "process.attach chat");

            // The resumed CLI's answer proves the conversation: the queue moves to it and drains.
            await GreetAsync(client, resumed);
            await UntilAsync(() => Output(client, resumed).Contains("Echo: held for later"), "the held prompt, sent by the new chat");
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task TheHandoverSurvivesADetach_AndAReattachingWindowIsToldWhereTheChatIs()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            string chat, terminal, sm;
            await using (var first = await DaemonWireClient.ConnectAsync(server))
            {
                sm = await ConnectAsync(first);
                chat = await SpawnChatAsync(first, sm, claude!);
                terminal = await ToTerminalAsync(first, chat, sm);
            }

            await using var second = await DaemonWireClient.ConnectAsync(server);
            var during = Ok(await second.RequestAsync("process.transcript", new { processId = chat }), "process.transcript in the terminal");
            Assert.Equal("terminal", during.GetProperty("handover").GetProperty("state").GetString());
            Assert.Equal(terminal, during.GetProperty("handover").GetProperty("terminalProcessId").GetString());

            Ok(await second.RequestAsync("process.attach", new { processId = terminal, sessionManagerId = sm }), "process.attach terminal");
            await TypeAsync(second, terminal, "/exit\r");
            await UntilAsync(() => HandoverSaid(second, chat, "terminal-exited"), "the exit, told to the window that is there now");

            var after = Ok(await second.RequestAsync("process.transcript", new { processId = chat }), "process.transcript after the terminal");
            Assert.True(after.GetProperty("handover").GetProperty("canReturn").GetBoolean());

            // Closing the chat ends the handover with it: nothing waits to come back.
            Ok(await second.RequestAsync("process.transcript", new { processId = chat, forget = true }), "forget");
            Assert.Equal(0, server.ProcessHandlerForTests.TerminalHandoversForTest.Count);
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AChatThatHasNotStartedItsConversation_CannotHandOver()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            // A shell is not a /claude chat.
            var shell = Ok(await client.RequestAsync("process.spawn", new
            {
                sessionManagerId = sm, command = "/bin/sh", args = new[] { "-c", "sleep 30" }, usePty = false, cols = 80, rows = 24,
            }), "process.spawn").GetProperty("processId").GetString()!;
            var refused = await HandoverAsync(client, shell, "terminal");
            Assert.True(refused.TryGetProperty("error", out _));
            Assert.Equal(0, server.ProcessHandlerForTests.TerminalHandoversForTest.Count);
            Ok(await client.RequestAsync("process.kill", new { processId = shell }), "process.kill");
        }
        finally { await server.DisposeAsync(); }
    }
}
