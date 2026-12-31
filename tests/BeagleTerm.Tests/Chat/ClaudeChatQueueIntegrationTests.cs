using System.Text;
using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The <c>/claude</c> prompt queue (design §6.1, D2b) end to end: an in-process daemon, the real <c>process.*</c>
/// handler and a real (mock) Claude CLI over pipes (<c>tests/playwright/fixtures/mock-claude.js</c>, behind a
/// <c>claude</c> wrapper script so the daemon knows the chat for what it is). The daemon writes the queued prompts to
/// the CLI's stdin itself; nothing here plays the window's part. Unix only (the wrapper is a shell script); skips
/// rather than lies when node is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class ClaudeChatQueueIntegrationTests : IDisposable
{
    private readonly TestTempDir _binTemp = TestTempDir.Create("claude-queue");
    private string _bin => _binTemp.Path;

    public void Dispose()
    {
        _binTemp.Dispose();
    }

    private static readonly string[] StreamArgs =
        ["--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--permission-prompt-tool", "stdio"];

    /// <summary>A <c>claude</c> on disk that is the mock: the daemon recognises a /claude chat by its program's name.</summary>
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

    private static async Task<string> ConnectAsync(DaemonWireClient client)
    {
        var sm = Ok(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect");
        return sm.GetProperty("sessionManagerId").GetString()!;
    }

    private static async Task<(string ProcessId, JsonElement Reply)> SpawnAsync(
        DaemonWireClient client, string sm, string claude, string[]? extra = null, string? adoptQueueOf = null)
    {
        var args = StreamArgs.Concat(extra ?? []).ToArray();
        var spawn = Ok(await client.RequestAsync("process.spawn", new
        {
            sessionManagerId = sm, command = claude, args, usePty = false, cols = 80, rows = 24, adoptQueueOf,
        }), "process.spawn");
        var pid = spawn.GetProperty("processId").GetString()!;
        await GreetAsync(client, pid);
        return (pid, spawn);
    }

    /// <summary>
    /// What a window does with a chat it opened: ask the CLI to <c>initialize</c>. The answer is the first the CLI says of
    /// itself; its init comes only with the first prompt.
    /// </summary>
    private static async Task GreetAsync(DaemonWireClient client, string pid)
    {
        const string hello = """{"type":"control_request","request_id":"hello","request":{"subtype":"initialize"}}""";
        Ok(await client.RequestAsync("process.input", new
        {
            processId = pid, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(hello + "\n")),
        }), "process.input initialize");
        await UntilAsync(() => Output(client, pid).Contains("\"control_response\""), "the CLI's answer to initialize");
    }

    private static string Decode(JsonElement p) =>
        p.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetString(Convert.FromBase64String(d.GetString()!)) : "";

    /// <summary>Everything the CLI has written to the client so far, for one process.</summary>
    private static string Output(DaemonWireClient client, string pid) => string.Concat(client.Notifications()
        .Where(e => Method(e) == "process.output" && Params(e).GetProperty("processId").GetString() == pid)
        .Select(e => Decode(Params(e))));

    private static async Task SendPromptAsync(DaemonWireClient client, string pid, string text)
    {
        var line = JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } }) + "\n";
        Ok(await client.RequestAsync("process.input", new
        {
            processId = pid, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(line)), turnStart = true,
        }), "process.input");
    }

    private static async Task<JsonElement> QueueAsync(DaemonWireClient client, string pid, string op, string? text = null, string? itemId = null)
        => Ok(await client.RequestAsync("process.queue", new { processId = pid, op, text, itemId }), $"process.queue {op}");

    private static List<string> Sent(DaemonWireClient client, string pid) => client.Notifications()
        .Where(e => Method(e) == "process.queue" && Params(e).GetProperty("processId").GetString() == pid
            && Params(e).TryGetProperty("sent", out var s) && s.ValueKind == JsonValueKind.Object)
        .Select(e => Params(e).GetProperty("sent").GetProperty("text").GetString()!)
        .ToList();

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

    [SkippableFact]
    public async Task AQueuedPrompt_IsWrittenByTheDaemon_AfterTheResult_AndSaysSo()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var (pid, spawned) = await SpawnAsync(client, sm, claude!);
            Assert.True(spawned.GetProperty("queues").GetBoolean(), "the daemon says it keeps this chat's queue");

            await SendPromptAsync(client, pid, "/slow 800");
            var reply = await QueueAsync(client, pid, "add", "queued one");
            Assert.Equal("queued one", reply.GetProperty("queue").GetProperty("items")[0].GetProperty("text").GetString());

            await UntilAsync(() => Output(client, pid).Contains("Echo: queued one"), "the queued prompt's answer");
            var output = Output(client, pid);
            Assert.True(output.IndexOf("Slow: done", StringComparison.Ordinal) < output.IndexOf("Echo: queued one", StringComparison.Ordinal),
                "sent only after the running turn's result");
            Assert.Equal(["queued one"], Sent(client, pid));
            var heard = client.Notifications().ToList();
            var told = heard.FindIndex(e => Method(e) == "process.queue"
                && Params(e).TryGetProperty("sent", out var sent) && sent.ValueKind == JsonValueKind.Object);
            var answered = heard.FindIndex(e => Method(e) == "process.output" && Decode(Params(e)).Contains("Echo: queued one"));
            Assert.InRange(answered, told + 1, int.MaxValue);
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task InterruptAndSend_InterruptsTheTurn_AndSendsOnceItEnds()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var (pid, _) = await SpawnAsync(client, sm, claude!);

            await SendPromptAsync(client, pid, "/hang");
            await UntilAsync(() => Output(client, pid).Contains("Working on it"), "the hanging turn");
            await QueueAsync(client, pid, "interrupt", "urgent");

            await UntilAsync(() => Output(client, pid).Contains("Echo: urgent"), "the interrupting prompt's answer");
            var output = Output(client, pid);
            Assert.True(output.IndexOf("\"interrupted\"", StringComparison.Ordinal) < output.IndexOf("Echo: urgent", StringComparison.Ordinal),
                "sent only after the interrupted turn's result");
            Assert.Equal(["urgent"], Sent(client, pid));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AFailedTurn_PausesTheQueue_AndResumeSendsIt()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var (pid, _) = await SpawnAsync(client, sm, claude!);

            await SendPromptAsync(client, pid, "/slow 600");
            await QueueAsync(client, pid, "add", "/fail");
            await QueueAsync(client, pid, "add", "after the failure");

            await client.WaitForNotificationAsync("process.queue", match: e => Params(e).GetProperty("processId").GetString() == pid
                && Paused(Params(e).GetProperty("queue")) is not null);
            Assert.Equal(["/fail"], Sent(client, pid));
            Assert.DoesNotContain("Echo: after the failure", Output(client, pid));

            await QueueAsync(client, pid, "resume");
            await UntilAsync(() => Output(client, pid).Contains("Echo: after the failure"), "the resumed prompt");
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task TheQueueSurvivesADetach_AndKeepsDraining_AndAttachCarriesIt()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        try
        {
            string pid, sm;
            await using (var first = await DaemonWireClient.ConnectAsync(server))
            {
                sm = await ConnectAsync(first);
                (pid, _) = await SpawnAsync(first, sm, claude!);
                await SendPromptAsync(first, pid, "/slow 1500");
                await QueueAsync(first, pid, "add", "while away");
                await QueueAsync(first, pid, "add", "still queued");
            }

            // Nobody attached: the daemon drains it anyway (the slow turn ends ~1.5s after the detach, and each queued
            // prompt follows the previous one's result). Attach only once that has had time to happen.
            await Task.Delay(TimeSpan.FromSeconds(4));
            await using var second = await DaemonWireClient.ConnectAsync(server);
            var attached = Ok(await second.RequestAsync("process.attach", new { processId = pid, sessionManagerId = sm }), "process.attach");
            Assert.Equal(JsonValueKind.Object, attached.GetProperty("queue").ValueKind);

            // The pipe's attach replays its transcript from the top: what the CLI answered while nobody was there.
            await UntilAsync(() => Output(second, pid).Contains("Echo: still queued"), "the queue to have drained with nobody attached");
            Assert.Contains("Echo: while away", Output(second, pid));
            Assert.Equal(0, attached.GetProperty("queue").GetProperty("items").GetArrayLength());
        }
        finally { await server.DisposeAsync(); }
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        List<string> all = ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args];
        var r = await ProcessRunner.RunCappedAsync("git", all, CancellationToken.None,
            new ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
    }

    /// <summary>The chat's queue as the daemon last announced it.</summary>
    private static JsonElement? LastQueue(DaemonWireClient client, string pid) => client.Notifications()
        .Where(e => Method(e) == "process.queue" && Params(e).GetProperty("processId").GetString() == pid)
        .Select(e => (JsonElement?)Params(e).GetProperty("queue")).LastOrDefault();

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)] // the chat is in a linked worktree: the copy is made from the main folder, and lacks what is uncommitted where the chat is
    public async Task AWaitingPrompt_StartsAThreadInItsOwnFolder_AndComesBackWhenTheThreadIsStopped(bool linked)
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var repo = Path.Combine(_bin, "app");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await File.WriteAllTextAsync(Path.Combine(repo, "src", "a.txt"), "a\n");
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "add", "src");
        await GitAsync(repo, "commit", "-q", "-m", "first");
        if (linked)
        {
            var mine = Path.Combine(_bin, "mine");
            await GitAsync(repo, "worktree", "add", "-q", "--detach", mine);
            repo = mine;
        }
        await File.WriteAllTextAsync(Path.Combine(repo, "src", "b.txt"), "not committed\n");

        var server = Daemon.CreateIsolatedForTests();
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var sm = await ConnectAsync(client);
            var chat = Ok(await client.RequestAsync("process.spawn", new
            {
                sessionManagerId = sm, command = claude, args = StreamArgs, usePty = false, cols = 80, rows = 24, cwd = Path.Combine(repo, "src"),
            }), "process.spawn").GetProperty("processId").GetString()!;
            await GreetAsync(client, chat);
            await SendPromptAsync(client, chat, "/hang");
            var added = await QueueAsync(client, chat, "add", "something else");
            var itemId = added.GetProperty("queue").GetProperty("items")[0].GetProperty("id").GetString()!;
            await QueueAsync(client, chat, "thread", itemId: itemId);
            await UntilAsync(() => LastQueue(client, chat) is { } q && q.GetProperty("items").GetArrayLength() == 1
                && q.GetProperty("items")[0].TryGetProperty("thread", out var t) && t.ValueKind == JsonValueKind.Object, "the thread's folder");

            var spawn = new
            {
                sessionManagerId = sm, command = claude, args = StreamArgs, usePty = false, cols = 80, rows = 24,
                cwd = repo, threadOf = chat, threadItem = itemId,
            };
            var thread = Ok(await client.RequestAsync("process.spawn", spawn), "process.spawn thread").GetProperty("processId").GetString()!;
            await UntilAsync(() => Output(client, thread).Contains("Echo: something else"), "the thread's first answer");
            Assert.Equal(["something else"], Sent(client, thread));
            Assert.Empty(Sent(client, chat));

            // The chat's queue and the thread's output are told apart, in no order between them.
            await UntilAsync(() => LastQueue(client, chat) is { } q && q.GetProperty("items").GetArrayLength() == 0, "the message to leave the chat's queue");
            // The daemon, not the window, chose the folder: the chat's own place in the copy.
            var queue = LastQueue(client, chat)!.Value;
            var row = Assert.Single(queue.GetProperty("threads").EnumerateArray());
            Assert.Equal(thread, row.GetProperty("chatId").GetString());
            var folder = row.GetProperty("cwd").GetString()!;
            Assert.StartsWith(Path.Combine(_bin, ".worktrees", "app-thread-"), folder);
            Assert.Equal("src", Path.GetFileName(folder));
            Assert.True(File.Exists(Path.Combine(folder, "a.txt")));
            Assert.False(File.Exists(Path.Combine(folder, "b.txt")));
            Assert.Equal(1, row.GetProperty("uncommitted").GetInt32());

            // Its turn over, the chat shows what it said and what is new in its folder.
            await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "changed\n");
            await File.WriteAllTextAsync(Path.Combine(folder, "new.txt"), "brand new\n");
            await SendPromptAsync(client, thread, "again");
            JsonElement Row() => LastQueue(client, chat)!.Value.GetProperty("threads")[0];
            await UntilAsync(() => Row().GetProperty("result") is { ValueKind: JsonValueKind.Object } r
                && r.GetProperty("message").GetString() == "Echo: again", "the thread's result");
            Assert.Equal(["src/a.txt", "src/new.txt"],
                Row().GetProperty("result").GetProperty("names").EnumerateArray().Select(n => n.GetString()!).Order());
            var change = Ok(await client.RequestAsync("process.threadDiff", new { processId = chat, itemId }), "process.threadDiff");
            var diff = change.GetProperty("diff").GetString()!;
            Assert.Contains("+changed", diff);
            Assert.Contains("+brand new", diff);
            Assert.False(change.GetProperty("truncated").GetBoolean());
            // No judge runs here: text being typed is asked about without an error, and gets no title.
            var hint = Ok(await client.RequestAsync("process.threadHint", new { processId = chat, text = "write a changelog for the last release" }), "process.threadHint");
            Assert.False(hint.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String);

            // The same message cannot start a second agent.
            var again = await client.RequestAsync("process.spawn", spawn);
            Assert.Equal("thread-gone", again.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

            // What it wrote is on no other branch: its row names the branch, and stays until the work is merged or dropped.
            foreach (var op in new[] { "threadBack", "threadHide" })
            {
                var refused = await client.RequestAsync("process.queue", new { processId = chat, op, itemId });
                Assert.Contains("2 files nobody committed are on thread/", refused.GetProperty("error").GetProperty("message").GetString());
            }
            Assert.Equal(thread, Row().GetProperty("chatId").GetString());

            await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), await File.ReadAllTextAsync(Path.Combine(repo, "src", "a.txt")));
            File.Delete(Path.Combine(folder, "new.txt"));
            var back = await QueueAsync(client, chat, "threadBack", itemId: itemId);
            Assert.Equal("something else", back.GetProperty("queue").GetProperty("items")[0].GetProperty("text").GetString());
            Assert.Equal(0, back.GetProperty("queue").GetProperty("threads").GetArrayLength());
            Assert.True(Directory.Exists(folder));
        }
        finally { await server.DisposeAsync(); }
    }

    [SkippableFact]
    public async Task AfterARestart_TheQueueIsReadBackPaused_AndARestartOfTheChatAdoptsIt()
    {
        var claude = FakeClaude();
        Skip.If(claude is null, "node, a Unix shell or mock-claude.js is unavailable");
        var server = Daemon.CreateIsolatedForTests();
        server.KeepStateRootOnDisposeForTests = true;
        var root = server.IsolatedStateRootForTests!;
        Daemon? next = null;
        try
        {
            string pid;
            await using (var client = await DaemonWireClient.ConnectAsync(server))
            {
                var sm = await ConnectAsync(client);
                (pid, _) = await SpawnAsync(client, sm, claude!);
                await SendPromptAsync(client, pid, "/hang");
                await QueueAsync(client, pid, "add", "after the restart");
                await server.FlushTranscriptsForTestsAsync();
            }
            await server.DisposeAsync();

            next = Daemon.CreateSuccessorForTests(server);
            await using var again = await DaemonWireClient.ConnectAsync(next);
            var recovered = Ok(await again.RequestAsync("process.transcript", new { processId = pid }), "process.transcript");
            var queue = recovered.GetProperty("queue");
            Assert.Equal("after the restart", queue.GetProperty("items")[0].GetProperty("text").GetString());
            Assert.NotNull(Paused(queue));

            // Restart the chat with a --resume the CLI honours (the mock adopts the id): the queue moves and drains.
            var sm2 = await ConnectAsync(again);
            var conversation = Guid.NewGuid().ToString();
            var (restarted, _) = await SpawnAsync(again, sm2, claude!, ["--resume", conversation], adoptQueueOf: pid);
            await UntilAsync(() => Output(again, restarted).Contains("Echo: after the restart"), "the adopted prompt");
            Assert.Equal(["after the restart"], Sent(again, restarted));
        }
        finally
        {
            if (next is not null) await next.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch { /* a test's temp dir */ }
        }
    }
}
