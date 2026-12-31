using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// One <c>/claude</c> chat over the wire: what a window is sent live, what a reload is sent, and what it reads page by page are the
/// same lines with the same ids and times.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class ClaudeChatHistoryTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("chat-history");
    private readonly SessionManagerInstance _sm = new(Guid.NewGuid().ToString("N"), "client-1");
    private readonly List<FedProgram> _programs = [];
    private readonly TranscriptStore _store;
    private readonly ProcessRpcHandler _handler;
    private readonly ServerClient _client;
    private readonly WireCapture _wire;
    private long _id;

    public ClaudeChatHistoryTests()
    {
        _store = new TranscriptStore(_temp.File("t"));
        (_client, _wire) = WireCapture.NewClient();
        _sm.Transcripts = _store;
        _sm.SpawnPipesAsync = (_, _, _, _, _) =>
        {
            var program = new FedProgram();
            _programs.Add(program);
            return Task.FromResult<IPtyConnection>(program);
        };
        _handler = new ProcessRpcHandler(new ConcurrentDictionary<string, SessionManagerInstance> { [_sm.Id] = _sm },
            new ConcurrentDictionary<string, ServerClient> { [_client.Id] = _client }, _store);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var program in _programs) program.Dispose();
        _sm.Dispose();
        await _store.DisposeAsync();
        _temp.Dispose();
    }

    private async Task<JsonElement> CallAsync(string method, object args)
    {
        var id = Interlocked.Increment(ref _id);
        await _handler.HandleAsync(method, _client,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest((int)id, method, args))!, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        var reply = await _wire.ReplyAsync(id, TestTimeouts.Hang);
        Assert.False(reply.TryGetProperty("error", out var error), error.ValueKind == JsonValueKind.Undefined ? "" : error.ToString());
        return reply.GetProperty("result");
    }

    private async Task<(string Chat, FedProgram Cli, JsonElement Reply)> SpawnAsync(string? instead = null)
    {
        var reply = await CallAsync("process.spawn", new { sessionManagerId = _sm.Id, command = "/stubbed/claude", args = Array.Empty<string>(), usePty = false, adoptQueueOf = instead });
        return (reply.GetProperty("processId").GetString()!, _programs[^1], reply);
    }

    /// <summary>A prompt, and the CLI's answer with a call in it, read to its end.</summary>
    private async Task TurnAsync(string chat, FedProgram cli, int n, int size = 100)
    {
        var sent = await CallAsync("process.input", new { processId = chat, turnStart = true,
            data = Convert.ToBase64String(Encoding.UTF8.GetBytes($$$"""{"type":"user","message":{"role":"user","content":"prompt {{{n}}}"}}""" + "\n")) });
        Assert.False(sent.TryGetProperty("unsaved", out _));
        cli.Feed($$$"""{"type":"assistant","message":{"id":"m{{{n}}}","role":"assistant","content":[{"type":"tool_use","id":"call{{{n}}}","name":"Bash","input":{"command":"{{{new string('a', size)}}}"}}]}}""" + "\n");
        cli.Feed($$$"""{"type":"result","subtype":"success","duration_ms":1000,"total_cost_usd":{{{n + 1}}}.5,"usage":{"input_tokens":10,"output_tokens":2},"n":{{{n}}}}""" + "\n");
        await _wire.WaitForAsync(f => OutputOf(f, chat).Contains($"\"n\":{n}}}", StringComparison.Ordinal), TestTimeouts.Hang);
    }

    private static string OutputOf(JsonElement frame, string chat) =>
        frame.TryGetProperty("method", out var method) && method.GetString() == "process.output"
        && frame.GetProperty("params") is var told && told.GetProperty("processId").GetString() == chat
            ? Text(told.GetProperty("data")) : "";

    private static string Text(JsonElement chunk) => Encoding.UTF8.GetString(Convert.FromBase64String(chunk.GetString()!));

    private static string Text(JsonElement page, string chunks) => string.Concat(page.GetProperty(chunks).EnumerateArray().Select(Text));

    private async Task<string> ReadAllBeforeAsync(string chat, string? before)
    {
        var whole = "";
        while (before is not null)
        {
            var page = await CallAsync("chat.history", new { chat = "claude", id = chat, before });
            Assert.True(page.GetProperty("found").GetBoolean());
            whole = Text(page, "lines") + whole;
            before = Before(page);
        }
        return whole;
    }

    private static string? Before(JsonElement of) => of.TryGetProperty("before", out var before) ? before.GetString() : null;

    [Fact]
    public async Task AReloadAndTheOlderPages_AreTheWholeChat_OnceAndInOrder()
    {
        var (chat, cli, _) = await SpawnAsync();
        const int turns = 60;
        for (var n = 0; n < turns; n++) await TurnAsync(chat, cli, n, size: 20_000);

        var attached = await CallAsync("process.attach", new { processId = chat, page = true });
        var before = Before(attached);
        Assert.NotNull(before);
        var older = await ReadAllBeforeAsync(chat, before);

        var record = string.Concat((await ChatRecord.OfClaude(_store, chat).ReadOutputAsync(CancellationToken.None)).Select(Encoding.UTF8.GetString));
        Assert.StartsWith(older, record);
        var prompts = record.Split('\n').Where(l => l.Contains("\"content\":\"prompt ", StringComparison.Ordinal)).ToList();
        Assert.Equal(turns, prompts.Count);
        Assert.All(prompts.Select((line, n) => (line, n)), p => Assert.Contains($"\"prompt {p.n}\"", p.line));
        Assert.All(prompts, line =>
        {
            var root = JsonDocument.Parse(line).RootElement;
            Assert.True(root.GetProperty("timestamp").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(-1));
            Assert.False(string.IsNullOrEmpty(root.GetProperty("uuid").GetString()));
        });

        var inFront = older.Split('\n').Count(l => l.Contains("\"content\":\"prompt ", StringComparison.Ordinal));
        var totals = (await CallAsync("chat.history", new { chat = "claude", id = chat, before, totals = true })).GetProperty("totals");
        Assert.InRange(inFront, 1, turns - 1);
        Assert.Equal(inFront, totals.GetProperty("turns").GetInt32());
        Assert.Equal(inFront, totals.GetProperty("toolCalls").GetInt32());
        Assert.Equal(inFront * 10, totals.GetProperty("inputTokens").GetInt64());
        Assert.Equal(inFront * 1000, totals.GetProperty("workingMs").GetDouble());
        Assert.Equal(inFront + 0.5, totals.GetProperty("costUsd").GetDouble());
    }

    /// <summary>What the user answered is in the record, where it was answered.</summary>
    [Fact]
    public async Task AnAnswerToAQuestion_IsInTheRecord()
    {
        var (chat, cli, _) = await SpawnAsync();
        await TurnAsync(chat, cli, 0);
        await CallAsync("process.input", new { processId = chat, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"type":"control_response","response":{"subtype":"success","request_id":"r1","response":{"behavior":"allow"}}}""" + "\n")) });

        var page = Text(await CallAsync("chat.history", new { chat = "claude", id = chat }), "lines");
        var answer = page.Split('\n').Single(l => l.StartsWith("""{"type":"beagleterm_answer",""", StringComparison.Ordinal));
        Assert.Contains("\"request_id\":\"r1\"", answer);
        Assert.Contains("\"behavior\":\"allow\"", answer);
        Assert.True(page.IndexOf("prompt 0", StringComparison.Ordinal) < page.IndexOf(answer, StringComparison.Ordinal));
    }

    /// <summary>An answer Claude never got is not in the record as one.</summary>
    [Fact]
    public async Task AnAnswerThatWasNotWritten_IsNotInTheRecord()
    {
        var (chat, cli, _) = await SpawnAsync();
        await TurnAsync(chat, cli, 0);
        var process = _sm.GetProcess(chat)!;
        var refused = process.WriteInputUnless(() => InputOutcome.Refused("test"), Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"type\":\"control_response\",\"response\":{\"subtype\":\"success\",\"request_id\":\"r1\",\"response\":{\"behavior\":\"allow\"}}}\n")));
        Assert.NotNull(refused);
        Assert.DoesNotContain("beagleterm_answer", Text(await CallAsync("chat.history", new { chat = "claude", id = chat }), "lines"));
    }

    /// <summary>A chat another client holds is read by who may attach to it.</summary>
    [Fact]
    public async Task AChatAnotherClientHolds_IsNotReadByAProgram()
    {
        var (chat, cli, _) = await SpawnAsync();
        await TurnAsync(chat, cli, 0);
        var (other, wire) = WireCapture.NewClient();
        await _handler.HandleAsync("chat.history", other,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(900, "chat.history", new { chat = "claude", id = chat }))!, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.True((await wire.ReplyAsync(900, TestTimeouts.Hang)).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task APromptThatCouldNotBeSaved_IsSaidToBe()
    {
        var (chat, _, _) = await SpawnAsync();
        _store.AppendingForTests = _ => throw new IOException("full");

        var sent = await CallAsync("process.input", new { processId = chat, turnStart = true,
            data = Convert.ToBase64String("""{"type":"user","message":{"role":"user","content":"hello"}}"""u8) });

        Assert.True(sent.GetProperty("written").GetBoolean());
        Assert.True(sent.GetProperty("unsaved").GetBoolean());
    }

    /// <summary>The answer to a prompt is the word that it is on file: the end of the server right after it loses nothing.</summary>
    [Fact]
    public async Task WhatWasSaidToBeSent_IsThere_WhenTheServerIsKilledRightAfter()
    {
        var (chat, cli, _) = await SpawnAsync();
        for (var n = 0; n < 20; n++) await TurnAsync(chat, cli, n);

        // Nothing is flushed or closed: the next server reads the files as they lie.
        await using var next = new TranscriptStore(_temp.File("t"));
        var record = string.Concat((await ChatRecord.OfClaude(next, chat).ReadOutputAsync(CancellationToken.None)).Select(Encoding.UTF8.GetString));

        Assert.All(Enumerable.Range(0, 20), n => Assert.Contains($"\"prompt {n}\"", record));
    }

    /// <summary>A program whose output the test feeds.</summary>
    private sealed class FedProgram : IPtyConnection
    {
        private readonly System.IO.Pipelines.Pipe _output = new();
        private volatile bool _gone;

        public FedProgram() => ReaderStream = _output.Reader.AsStream();

        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067

        public void Feed(string text) => _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask().GetAwaiter().GetResult();

        public void Kill()
        {
            _gone = true;
            _output.Writer.Complete();
        }

        public bool WaitForExit(int milliseconds) => _gone;
        public void Resize(int cols, int rows) { }
        public void Dispose() => Kill();
    }
}
