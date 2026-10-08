using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Client-supplied terminal geometry is bounded before anything is allocated for it. Every PTY
/// carries a server-side emulator sized cols × (rows + scrollback), so an unbounded resize was a
/// way to make the daemon that holds every session allocate gigabytes.
/// </summary>
public class TerminalGeometryTests
{
    [Theory]
    [InlineData(80, 24, true)]
    [InlineData(TerminalGeometry.MaxCols, 500, true)]
    [InlineData(1000, TerminalGeometry.MaxRows, true)]
    [InlineData(0, 24, false)]
    [InlineData(80, -1, false)]
    [InlineData(TerminalGeometry.MaxCols + 1, 24, false)]
    [InlineData(80, TerminalGeometry.MaxRows + 1, false)]
    [InlineData(TerminalGeometry.MaxCols, TerminalGeometry.MaxRows, false)] // over the cell cap
    [InlineData(int.MaxValue, int.MaxValue, false)]
    public void IsValid_BoundsEachAxisAndTheCellCount(int cols, int rows, bool expected)
        => Assert.Equal(expected, TerminalGeometry.IsValid(cols, rows));

    [Fact]
    public void Screen_IgnoresAnOversizedResize()
    {
        var screen = new PtyScreen("geometry-test", 80, 24);
        screen.Resize(1_000_000, 1_000_000); // must return, not try to allocate 10^12 cells
        screen.Feed("still alive"u8);
        Assert.NotNull(screen.TrySerialize());
    }

    [Fact]
    public void Screen_FallsBackToTheDefaultForAnOversizedConstruction()
    {
        var screen = new PtyScreen("geometry-test", int.MaxValue, int.MaxValue);
        screen.Feed("hello"u8);
        Assert.NotNull(screen.TrySerialize());
    }

    [Fact]
    public async Task ProcessResize_RefusesOversizedGeometry_AndLeavesTheProcessAlone()
    {
        var pty = new RecordingPty();
        var process = new ManagedProcess(new ProcessModel
        {
            Id = "p-geometry", SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, pty, onExited: null);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        Assert.True(process.TryClaim(client, null, null));
        var handler = new ProcessRpcHandler(new(), new());
        handler.SeedProcessForTest(process);

        using var doc = JsonDocument.Parse("""{ "processId": "p-geometry", "cols": 100000, "rows": 100000 }""");
        await handler.HandleAsync("process.resize", client,
            new JsonRpcRequest(1, "process.resize", doc.RootElement.Clone()), CancellationToken.None);

        using (var reply = JsonDocument.Parse(sink.ToArray()))
        {
            Assert.Equal(TerminalGeometry.InvalidMessage,
                reply.RootElement.GetProperty("error").GetProperty("message").GetString());
        }
        Assert.Equal(0, pty.ResizeCalls);
        Assert.Equal(80, process.Model.Cols);
        Assert.Throws<ArgumentOutOfRangeException>(() => process.Resize(100_000, 100_000));
        Assert.Equal(0, pty.ResizeCalls);
    }

    private sealed class RecordingPty : IPtyConnection
    {
        public int ResizeCalls;
        public Stream ReaderStream => Stream.Null;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int cols, int rows) => ResizeCalls++;
        public void Dispose() { }
    }
}
