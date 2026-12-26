using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// A <c>/claude</c> chat that a live upgrade hands over: its queue sends nothing before the new server serves. Until then the old one
/// can take the chat back, and would send the same prompt again. Model: chat-queue-handover.kdl.
/// </summary>
public sealed class QueueTakenOverTests : IAsyncLifetime
{
    private const string Chat = "chat-taken-over";

    private readonly string _dir = TestTemp.NewPath("queue-taken-over-");
    private readonly Cli _cli = new();
    private readonly List<IAsyncDisposable> _stores = [];
    private readonly List<ProcessRpcHandler> _servers = [];
    private ManagedProcess? _process;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var server in _servers) server.DisposeChatQueue();
        _process?.Dispose();
        _cli.Dispose();
        foreach (var store in _stores) await store.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private ProcessRpcHandler Server()
    {
        var store = new TranscriptStore(_dir);
        _stores.Add(store);
        var server = new ProcessRpcHandler(new(), new(), store);
        _servers.Add(server);
        return server;
    }

    [Fact]
    public async Task ItsQueue_SendsNothing_BeforeTheNewServerServes()
    {
        // The old server's queue: no agent runs there, so the prompt waits, and nobody stopped the queue.
        await Server().ChatQueueForTest.ApplyAsync(Chat, "add", "the next thing", null);

        var next = Server();
        Assert.Equal(ChatQueuePauses.Restored, next.ChatQueueForTest.Snapshot(Chat).Paused);
        _process = new ManagedProcess(new ProcessModel
        {
            Id = Chat, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "/stubbed/claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, _cli, onExited: null, hasScreen: false);
        next.AdoptHandedOver(_process, new HandedProcess
        {
            Id = Chat, SessionManagerId = "sm", Pid = 0, MasterFd = -1, Pidfd = -1, Command = "/stubbed/claude", Name = "claude", Cols = 80, Rows = 24,
        });

        // One op of the user goes through the chat's gate behind whatever the takeover has posted.
        await next.ChatQueueForTest.ApplyAsync(Chat, "add", "and one more", null).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(ChatQueuePauses.Restored, next.ChatQueueForTest.Snapshot(Chat).Paused);
        Assert.Equal("", _cli.Written);

        next.ContinueQueuesTakenOver();
        await EventWaiters.WaitForConditionAsync(() => _cli.Written.Contains("the next thing", StringComparison.Ordinal),
            TestTimeouts.Hang, "the queued prompt at the agent", TimeSpan.FromMilliseconds(10));
        Assert.DoesNotContain("and one more", _cli.Written, StringComparison.Ordinal); // its turn has not come
    }

    /// <summary>A claude that says nothing and records what it is sent.</summary>
    private sealed class Cli : IPtyConnection
    {
        private readonly System.IO.Pipelines.Pipe _output = new();
        private readonly Input _input = new();

        public Cli() => ReaderStream = _output.Reader.AsStream();

        public string Written => _input.Text;
        public Stream ReaderStream { get; }
        public Stream WriterStream => _input;
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int milliseconds) => false;
        public void Resize(int cols, int rows) { }
        public void Kill() => _output.Writer.Complete();
        public void Dispose() => _output.Writer.Complete();
    }

    private sealed class Input : MemoryStream
    {
        private readonly StringBuilder _text = new();

        public string Text { get { lock (_text) return _text.ToString(); } }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) { lock (_text) _text.Append(Encoding.UTF8.GetString(buffer)); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer.AsSpan(offset, count)); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Write(buffer.Span); return ValueTask.CompletedTask; }
    }
}
