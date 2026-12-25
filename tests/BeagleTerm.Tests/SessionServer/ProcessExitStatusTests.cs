using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>process.exited</c> says whether its <c>exitCode</c> is the program's own. A terminal adopted in a
/// live upgrade is not the daemon's child, so its status cannot be collected and the code is a
/// placeholder -1 (<c>AdoptedPtyConnection.UnknownExitCode</c>); the window drew that as a failed
/// "✗ -1" on a program that had quit normally. A placeholder is now flagged <c>exitCodeKnown: false</c>,
/// and a real -1 stays a real -1.
/// </summary>
public class ProcessExitStatusTests
{
    private class QuietPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new BlockingReader();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => -1;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class BlockingReader : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    /// <summary>A connection that, like an adopted terminal, may not know how its child ended.</summary>
    private sealed class AdoptedLikePty(bool known) : QuietPty, IExitStatusKnowledge
    {
        public bool ExitCodeKnown => known;
    }

    /// <summary>One a signal ended, whose end this daemon has not been told of yet: the library says 0 and the signal apart.</summary>
    private sealed class KilledPty(bool known) : IPtyConnection, IExitStatusKnowledge
    {
        private readonly QuietPty _quiet = new();
        public Stream ReaderStream => _quiet.ReaderStream;
        public Stream WriterStream => _quiet.WriterStream;
        public int Pid => 1;
        public int ExitCode => 0;
        public int ExitSignal => 9;
        public bool ExitCodeKnown => known;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }

    /// <summary>Ended just as its terminal is packed for a live upgrade, with nothing for the new daemon to ask.</summary>
    [Theory]
    [InlineData(true, 137)]
    [InlineData(false, null)]
    public void AKilledProgram_IsHandedOverAsKilled_NeverAsZero(bool known, int? handed)
    {
        var handler = new ProcessRpcHandler(new(), new());
        using var proc = new ManagedProcess(new ProcessModel
        {
            Id = "packed", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "make", Name = "make",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, new KilledPty(known), onExited: null) { ProcessTable = () => [] };
        handler.SeedProcessForTest(proc);
        Assert.Equal(handed, handler.DescribeForHandover(proc, 0, -1, null).ExitCode);
    }

    private static async Task<JsonElement> ExitNotificationAsync(IPtyConnection pty, Action<ManagedProcess>? before = null)
    {
        var id = "exit-" + Guid.NewGuid().ToString("N");
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var owner = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[owner.Id] = owner;
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        };
        var proc = new ManagedProcess(model, pty, onExited: null) { ProcessTable = () => [] };
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest(id, owner.Id);

        before?.Invoke(proc);
        handler.OnProcessExited("sm", id, -1);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string? line = null;
        while (line is null && DateTime.UtcNow < deadline)
        {
            line = Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.Contains("\"process.exited\"", StringComparison.Ordinal));
            if (line is null) await Task.Delay(20);
        }
        Assert.NotNull(line);
        return JsonDocument.Parse(line!).RootElement.GetProperty("params").Clone();
    }

    [Fact]
    public async Task AnAdoptedTerminalsPlaceholderCode_IsSaidToBeUnknown()
    {
        var p = await ExitNotificationAsync(new AdoptedLikePty(known: false));
        Assert.Equal(-1, p.GetProperty("exitCode").GetInt32());
        Assert.False(p.GetProperty("exitCodeKnown").GetBoolean());
        // The two connections that can end without a status say so through it.
        Assert.True(typeof(IExitStatusKnowledge).IsAssignableFrom(typeof(BeagleTerm.SessionServer.LiveUpgrade.AdoptedPtyConnection)));
        Assert.True(typeof(IExitStatusKnowledge).IsAssignableFrom(typeof(BeagleTerm.SessionServer.PtyHost.HostPtyConnection)));
    }

    [Fact]
    public async Task AnAdoptedTerminalWhoseStatusWasCollected_ReportsItsCode()
    {
        var p = await ExitNotificationAsync(new AdoptedLikePty(known: true));
        Assert.True(p.GetProperty("exitCodeKnown").GetBoolean());
    }

    [Fact]
    public async Task ARealMinusOne_FromAChildOfThisDaemon_StaysARealMinusOne()
    {
        var p = await ExitNotificationAsync(new QuietPty());
        Assert.Equal(-1, p.GetProperty("exitCode").GetInt32());
        Assert.True(p.GetProperty("exitCodeKnown").GetBoolean());
    }

    [Fact]
    public async Task AProgramThatNeverStarted_IsSaidInWords_WithWhatToStartAgain()
    {
        var clock = new FakeTimeProvider();
        var p = await ExitNotificationAsync(new QuietPty(), proc =>
        {
            proc.LaunchCwd = "/work";
            proc.StartClock = clock;
            proc.NeverRanProbe = _ => true;
            proc.StartReading();
            clock.Advance(ProgramNeverRan.Limit);
            clock.Advance(TimeSpan.FromSeconds(1));
        });
        Assert.False(p.GetProperty("exitCodeKnown").GetBoolean());
        Assert.StartsWith("claude did not start", p.GetProperty("failedStart").GetString());
        Assert.Equal(ProgramNeverRan.Cause, p.GetProperty("outcome").GetProperty("cause").GetString());
        Assert.Equal("claude", p.GetProperty("launch").GetProperty("command").GetString());
        Assert.Equal("/work", p.GetProperty("launch").GetProperty("cwd").GetString());
    }
}
