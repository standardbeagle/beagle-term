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
/// "The chat is in a terminal" is said once the old CLI is finished with, not once it is gone. Between the two its output is
/// still being read and it is still in the index, so <c>process.transcript</c> answered "live on this session server; attach
/// to it instead" for a chat the daemon had just said was in a terminal. The CLI here holds back the end of its output, so
/// that gap lasts as long as the test wants.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class ClaudeHandoverExitTests : IAsyncLifetime
{
    private const string Session = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private const string LastWords = "{\"type\":\"assistant\",\"said\":\"the last words\"}\n";

    private readonly string _dir = TestTemp.NewPath("handover-exit-");
    private readonly SessionManagerInstance _sm = new(Guid.NewGuid().ToString("N"), "client-1");
    private readonly HeldProgram _cli = new() { HoldsItsEnd = true };
    private readonly HeldProgram _terminal = new();
    private readonly TranscriptStore _store;
    private readonly ProcessRpcHandler _handler;
    private readonly ServerClient _client;
    private readonly WireCapture _wire;
    private string _chat = "";
    private long _id;
    private int _terminals;

    public ClaudeHandoverExitTests()
    {
        _store = new TranscriptStore(_dir);
        (_client, _wire) = WireCapture.NewClient();
        _sm.Transcripts = _store;
        _sm.JobControlBash = () => null;
        _sm.SpawnPipesAsync = (_, _, _, _, _) => Task.FromResult<IPtyConnection>(_cli);
        _sm.SpawnPtyAsync = (_, _) =>
        {
            Interlocked.Increment(ref _terminals);
            return Task.FromResult<IPtyConnection>(_terminal);
        };
        var managers = new ConcurrentDictionary<string, SessionManagerInstance> { [_sm.Id] = _sm };
        var clients = new ConcurrentDictionary<string, ServerClient> { [_client.Id] = _client };
        _handler = new ProcessRpcHandler(managers, clients, _store);
    }

    public async Task InitializeAsync()
    {
        var spawned = await CallAsync("process.spawn", new { sessionManagerId = _sm.Id, command = "/stubbed/claude", args = Array.Empty<string>(), usePty = false });
        _chat = spawned.GetProperty("result").GetProperty("processId").GetString()!;
        _cli.Feed($"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{Session}\"}}\n");
        await _wire.WaitForAsync(f => f.TryGetProperty("method", out var m) && m.GetString() == "process.output", TestTimeouts.Hang);
        Assert.Equal(Session, _handler.ClaudeConversationForTest(_chat));
    }

    public async Task DisposeAsync()
    {
        _cli.Dispose();
        _terminal.Dispose();
        _sm.Dispose();
        await _store.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private async Task<JsonElement> CallAsync(string method, object args)
    {
        var id = Interlocked.Increment(ref _id);
        await _handler.HandleAsync(method, _client,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest((int)id, method, args))!, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return await _wire.ReplyAsync(id, TestTimeouts.Hang);
    }

    private static string Error(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("message").GetString()! : "(no error)";

    [Fact]
    public async Task InATerminal_IsNotSaid_WhileTheOldCliIsStillBeingRead()
    {
        var handover = CallAsync("process.handover", new { processId = _chat, to = "terminal" });
        await _cli.Killed.WaitAsync(TestTimeouts.Hang);

        // Gone, and not finished with: every read still calls it live, so nothing may say it is elsewhere. The wait is for a
        // handover that does not wait to answer; one that does cannot, however long this looks.
        Assert.NotSame(handover, await Task.WhenAny(handover, Task.Delay(400)));
        Assert.Contains("is live on this session server", Error(await CallAsync("process.transcript", new { processId = _chat })));
        Assert.Equal("stopping", _handler.TerminalHandoversForTest.WireOf(_chat)!["state"]);
        Assert.Equal(0, Volatile.Read(ref _terminals));

        _cli.Finish(LastWords);
        var answer = (await handover).GetProperty("result").GetProperty("handover");
        Assert.Equal("terminal", answer.GetProperty("state").GetString());

        // From the answer on, every read agrees, and the conversation it hands back is all of it.
        var transcript = (await CallAsync("process.transcript", new { processId = _chat })).GetProperty("result");
        Assert.Equal("terminal", transcript.GetProperty("handover").GetProperty("state").GetString());
        var said = string.Concat(transcript.GetProperty("chunks").EnumerateArray().Select(c => Encoding.UTF8.GetString(Convert.FromBase64String(c.GetString()!))));
        Assert.EndsWith(LastWords, said);
        Assert.Contains("not found", Error(await CallAsync("process.attach", new { processId = _chat })));
        var row = (await CallAsync("process.list", new { sessionManagerId = _sm.Id })).GetProperty("result").GetProperty("processes")
            .EnumerateArray().FirstOrDefault(p => p.GetProperty("processId").GetString() == _chat);
        if (row.ValueKind == JsonValueKind.Object) Assert.Equal("Exited", row.GetProperty("state").GetString());
    }

    [Fact]
    public async Task AnExitThatIsNeverReported_OpensNoTerminal_AndTheChatMayBeHandedOverAgain()
    {
        _handler.HandoverExitTimeout = TimeSpan.FromMilliseconds(50);
        var refused = await CallAsync("process.handover", new { processId = _chat, to = "terminal" });
        Assert.Equal("stop-timed-out", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(0, Volatile.Read(ref _terminals));
        Assert.Equal(0, _handler.TerminalHandoversForTest.Count);

        _handler.HandoverExitTimeout = TestTimeouts.Hang;
        var again = CallAsync("process.handover", new { processId = _chat, to = "terminal" });
        _cli.Finish(LastWords);
        Assert.Equal("terminal", (await again).GetProperty("result").GetProperty("handover").GetProperty("state").GetString());
    }

    /// <summary>Its exit is reported before the handover has recorded which terminal it opened, and is not reported again.</summary>
    [Fact]
    public async Task ATerminalWhoseClaudeEndsAtOnce_IsToldAsExited_SoTheChatCanComeBack()
    {
        _terminal.Finish("claude: could not start\r\n");
        var handover = CallAsync("process.handover", new { processId = _chat, to = "terminal" });
        await _cli.Killed.WaitAsync(TestTimeouts.Hang);
        _cli.Finish(LastWords);

        var answer = (await handover).GetProperty("result").GetProperty("handover");
        Assert.Equal("terminal-exited", answer.GetProperty("state").GetString());
        Assert.True(answer.GetProperty("canReturn").GetBoolean());
    }

    /// <summary>A program whose output the test feeds. Killed, it is gone; its output ends then, or at <see cref="Finish"/>.</summary>
    private sealed class HeldProgram : IPtyConnection
    {
        private readonly System.IO.Pipelines.Pipe _output = new();
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _gone;

        public HeldProgram() => ReaderStream = _output.Reader.AsStream();

        public bool HoldsItsEnd { get; init; }
        public Task Killed => _killed.Task;
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067

        public void Feed(string text) => _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask().GetAwaiter().GetResult();

        public void Finish(string lastWords)
        {
            Feed(lastWords);
            _gone = true;
            _output.Writer.Complete();
        }

        public void Kill()
        {
            _gone = true;
            if (!HoldsItsEnd) _output.Writer.Complete();
            _killed.TrySetResult();
        }

        public bool WaitForExit(int milliseconds) => _gone;
        public void Resize(int cols, int rows) { }

        public void Dispose()
        {
            _gone = true;
            _output.Writer.Complete();
        }
    }
}
