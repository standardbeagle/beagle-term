using System.Collections.Concurrent;
using System.Text;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A command's terminal (<c>sm.terminal</c>) in the console timeline a reload rebuilds the transcript from. A program on
/// the terminal writes to it and to nothing else, so the timeline used to hold the command line alone: after a reload a
/// finished `./build.sh` came back as `$ ./build.sh` with an empty body, and a running one as two blocks — the history's
/// and the one restore drew from the terminal's record.
/// </summary>
public class CommandTerminalTimelineTests
{
    [Fact]
    public void TheTerminal_IsRecordedUnderItsCommand_AndItsLastScreenBecomesTheCommandsOutput()
    {
        var console = new ConsoleProcess("sm-timeline");
        console.AppendCommand("./build.sh", "x1");

        var lastScreen = SmRpcHandler.RecordCommandTerminal(console, "x1", "proc-1");
        console.AppendComplete(0, "x1");
        lastScreen("[600/600] linking\nbuild ok");

        var history = console.GetHistory();
        Assert.Equal(
            [HistoryEntryKind.Command, HistoryEntryKind.Terminal, HistoryEntryKind.Complete, HistoryEntryKind.Output],
            history.Select(e => e.Kind));
        Assert.All(history, e => Assert.Equal("x1", e.ExecutionId));

        var terminal = Assert.IsType<Dictionary<string, object?>>(history[1].Data);
        Assert.Equal("proc-1", terminal["processId"]);
        var output = Assert.IsType<OutputBlock>(history[3].Data);
        Assert.Equal("[600/600] linking\nbuild ok", output.Content);
        Assert.Equal(OutputStream.Stdout, output.Stream);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void ABlankLastScreen_AddsNoOutput(string? screen)
    {
        var console = new ConsoleProcess("sm-blank");
        console.AppendCommand("htop", "x2");
        SmRpcHandler.RecordCommandTerminal(console, "x2", "proc-2")(screen);

        Assert.DoesNotContain(console.GetHistory(), e => e.Kind == HistoryEntryKind.Output);
    }

    [Fact]
    public async Task ATerminalsExit_HandsItsLastScreenToTheSink_Once()
    {
        var handler = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>());
        var pty = new FeedablePty();
        var model = new ProcessModel
        {
            Id = "term-1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "./build.sh", Name = "build.sh",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        };
        using var proc = new ManagedProcess(model, pty, onExited: null, hasScreen: true);
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);

        var screens = new List<string?>();
        handler.WhenExitedReadLastScreen("term-1", screens.Add);
        pty.Feed("step 1\r\nstep 2\r\nbuild ok\r\n");
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until && !(proc.Pump.TryScreenTail(10, 1000) ?? "").Contains("build ok");)
            await Task.Delay(10);

        handler.OnProcessExited("sm", "term-1", 0);
        handler.OnProcessExited("sm", "term-1", 0);

        var screen = Assert.Single(screens);
        Assert.Equal("step 1\nstep 2\nbuild ok", screen);
    }

    private sealed class FeedablePty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _q = new();
        private readonly SemaphoreSlim _n = new(0);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public FeedablePty() => ReaderStream = new Reader(this);
        public void Feed(string s) { _q.Enqueue(Encoding.UTF8.GetBytes(s)); _n.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(FeedablePty p) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await p._n.WaitAsync(ct);
                p._q.TryDequeue(out var chunk);
                chunk!.CopyTo(b); return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }
}
