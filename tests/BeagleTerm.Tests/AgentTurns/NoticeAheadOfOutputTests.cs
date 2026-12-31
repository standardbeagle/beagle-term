using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// The notice that a queued prompt was sent reaches the chat's holder before Claude's answer to it
/// (docs/states/sent-notice-first.md). The notice and the output are written by two parts of the server; here the chain the
/// notice waits on is held up, so that the answer is always the faster one.
/// </summary>
public sealed class NoticeAheadOfOutputTests
{
    private const string Notice = """{"method":"process.queue","params":{}}""";

    [Fact]
    public async Task AnAnswerThatIsFaster_WaitsForTheNotice()
    {
        using var chat = new Chat();
        chat.HoldTheChainUp();
        chat.Process.SendOrdered(Notice, chat.Holder, [], aheadOfOutput: true);

        // The second chunk is read only once the first was given to the window, or was left waiting. Each stands behind its stamp.
        chat.Pty.Emit("the answer\n");
        chat.Pty.Emit("and more\n");
        await UntilAsync(() => chat.Process.Pump.BufferedChunkCount == 4);
        Assert.Empty(chat.Heard());

        chat.LetTheChainGo();
        await UntilAsync(() => chat.Output().EndsWith("and more\n", StringComparison.Ordinal));
        Assert.Equal("process.queue", chat.Heard()[0]);
        Assert.Equal("the answer\nand more\n", chat.Output());
    }

    [Fact]
    public async Task TheEnd_IsToldAfterTheNoticeAndTheAnswer()
    {
        using var chat = new Chat();
        chat.Process.Pump.EndClaimLimit = TimeSpan.Zero; // for an attach; a notice is waited for as long as it takes
        chat.HoldTheChainUp();
        chat.Process.SendOrdered(Notice, chat.Holder, [], aheadOfOutput: true);
        chat.Pty.Emit("the last words\n");
        chat.Pty.End();
        await UntilAsync(() => chat.Process.Model.State == ProcessModelState.Exited);
        Assert.False(chat.Ended.IsCompleted);

        chat.LetTheChainGo();
        await chat.Ended.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(["process.queue", "process.output"], chat.HeardAtTheEnd);
    }

    [Fact]
    public async Task AnotherWindowThatDoesNotRead_HoldsUpNeitherNoticeNorOutput()
    {
        using var chat = new Chat();
        chat.Process.SendOrdered(Notice, chat.Holder, [chat.Stuck], aheadOfOutput: true);
        chat.Process.SendOrdered(Notice, chat.Holder, [chat.Stuck], aheadOfOutput: true);
        chat.Pty.Emit("the answer\n");
        await UntilAsync(() => chat.Output() == "the answer\n");
        Assert.Equal(["process.queue", "process.queue", "process.output"], chat.Heard());
    }

    [Fact]
    public async Task ANoticeThatIsNoPrompt_HoldsNothing()
    {
        using var chat = new Chat();
        chat.HoldTheChainUp();
        chat.Process.SendOrdered(Notice, chat.Holder, []);
        chat.Pty.Emit("output\n");
        await UntilAsync(() => chat.Output() == "output\n");
        Assert.Equal(["process.output"], chat.Heard());
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = TestTimeouts.HangToken();
        while (!condition())
        {
            if (timeout.IsCancellationRequested) Assert.Fail("condition not met in time");
            await Task.Delay(5, CancellationToken.None);
        }
    }

    /// <summary>A pipes chat with its holder, and a client whose writes wait until the test lets them go.</summary>
    private sealed class Chat : IDisposable
    {
        private readonly Sink _sink = new(open: true);
        private readonly Sink _stuck = new(open: false);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Chat()
        {
            Holder = ClientOn(_sink);
            Stuck = ClientOn(_stuck);
            var model = new ProcessModel
            {
                Id = "chat", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow,
            };
            Process = new ManagedProcess(model, Pty, onExited: (_, _, _) =>
            {
                HeardAtTheEnd = Heard();
                _ended.TrySetResult();
            }, hasScreen: false);
            Process.AttachAndStartReading(Holder);
        }

        public Pipe Pty { get; } = new();
        public ManagedProcess Process { get; }
        public ServerClient Holder { get; }
        public ServerClient Stuck { get; }
        public Task Ended => _ended.Task;
        public List<string> HeardAtTheEnd { get; private set; } = [];

        /// <summary>The next notice waits behind one that cannot be written yet.</summary>
        public void HoldTheChainUp() => Process.SendOrdered(Notice, Stuck, []);
        public void LetTheChainGo() => _stuck.Open();

        private List<JsonElement> Lines() => Encoding.UTF8.GetString(_sink.Written())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToList();

        public List<string> Heard() => Lines().Select(line => line.GetProperty("method").GetString()!).ToList();

        public string Output() => ChatStamps.Without(string.Concat(Lines().Where(line => line.GetProperty("method").GetString() == "process.output")
            .Select(line => Encoding.UTF8.GetString(line.GetProperty("params").GetProperty("data").GetBytesFromBase64()))));

        private static ServerClient ClientOn(Stream sink) =>
            new(new StreamReader(Stream.Null), new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });

        public void Dispose()
        {
            _stuck.Open();
            Process.Dispose();
        }
    }

    /// <summary>What a client was sent. A closed one takes nothing until it is opened.</summary>
    private sealed class Sink : MemoryStream
    {
        private readonly MemoryStream _written = new();
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Sink(bool open)
        {
            if (open) Open();
        }

        public void Open() => _open.TrySetResult();
        public byte[] Written() { lock (_written) return _written.ToArray(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await _open.Task.WaitAsync(ct);
            lock (_written) _written.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }

    /// <summary>A program on pipes whose output the test writes, one read per chunk.</summary>
    private sealed class Pipe : IPtyConnection
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private volatile bool _ended;

        public Pipe() => ReaderStream = new Reader(_chunks.Reader);

        public void Emit(string text) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public void End() { _ended = true; _chunks.Writer.TryComplete(); }

        public int Pid => 4321;
        public int ExitCode => 0;
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Resize(int cols, int rows) { }
        public void Kill() => End();
        public bool WaitForExit(int milliseconds) => _ended;
        public void Dispose() => End();

        private sealed class Reader(ChannelReader<byte[]> chunks) : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (!await chunks.WaitToReadAsync(ct) || !chunks.TryRead(out var chunk)) return 0;
                chunk.CopyTo(buffer);
                return chunk.Length;
            }
        }
    }
}
