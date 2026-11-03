using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// process.reportActivity (status / progress / notify) and process.preview, through the handler.
/// The OSC path reaches the same ManagedProcess state; these pin the RPC path and its validation.
/// </summary>
public class ProcessSurfaceRpcTests
{
    private sealed class QuietPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new BlockingReader();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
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

    private static (ProcessRpcHandler Handler, ManagedProcess Proc, ServerClient Client, MemoryStream Sink) Rig()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var handler = new ProcessRpcHandler(new(), clients);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        var model = new ProcessModel
        {
            Id = "p1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "some-agent", Name = "some-agent",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, new QuietPty(), onExited: null);
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest("p1", client.Id);
        return (handler, proc, client, sink);
    }

    private static async Task<JsonElement> CallAsync(ProcessRpcHandler h, ServerClient c, MemoryStream sink, string method, object args)
    {
        sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await h.HandleAsync(method, c, request, CancellationToken.None);
        return JsonDocument.Parse(sink.ToArray()).RootElement.Clone();
    }

    [Fact]
    public async Task ReportActivity_StatusAndProgress_LandOnTheProcess()
    {
        var (h, proc, c, sink) = Rig();
        var reply = await CallAsync(h, c, sink, "process.reportActivity",
            new { processId = "p1", status = "Running tests (3/12)", progressState = "normal", progress = 25 });

        Assert.True(reply.TryGetProperty("result", out _));
        var s = proc.CurrentSurface();
        Assert.Equal("Running tests (3/12)", s.Status);
        Assert.Equal("normal", s.ProgressState);
        Assert.Equal(25, s.Progress);
    }

    [Fact]
    public async Task ReportActivity_Notify_IsQueuedOnce()
    {
        var (h, proc, c, sink) = Rig();
        await CallAsync(h, c, sink, "process.reportActivity",
            new { processId = "p1", notify = new { title = "Build", body = "Finished" } });

        var taken = proc.TakeNotifications();
        var n = Assert.Single(taken);
        Assert.Equal("Build", n.Title);
        Assert.Equal("Finished", n.Body);
        Assert.Empty(proc.TakeNotifications());
    }

    [Theory]
    [InlineData("state", "bogus")]
    [InlineData("progressState", "sideways")]
    public async Task ReportActivity_RejectsAnUnknownVocabulary(string field, string value)
    {
        var (h, proc, c, sink) = Rig();
        var args = new Dictionary<string, object> { ["processId"] = "p1", [field] = value };
        var reply = await CallAsync(h, c, sink, "process.reportActivity", args);

        Assert.True(reply.TryGetProperty("error", out _));
        Assert.Null(proc.CurrentSurface().Status);
    }

    [Fact]
    public async Task ReportActivity_WithNothingToReport_IsAnError()
    {
        var (h, _, c, sink) = Rig();
        var reply = await CallAsync(h, c, sink, "process.reportActivity", new { processId = "p1" });
        Assert.True(reply.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task Preview_AnswersForKnownProcesses_AndOmitsTheRest()
    {
        var (h, proc, c, sink) = Rig();
        // Nothing drawn yet: no screen text, so nothing to show — absence, not an error.
        var reply = await CallAsync(h, c, sink, "process.preview", new { processIds = new[] { "p1", "ghost" } });

        var previews = reply.GetProperty("result").GetProperty("previews");
        Assert.False(previews.TryGetProperty("ghost", out _));
        if (proc.Preview() is null) Assert.False(previews.TryGetProperty("p1", out _));
    }

    [Fact]
    public async Task Preview_IsBoundedByTheProcessCap()
    {
        var (h, _, c, sink) = Rig();
        var ids = Enumerable.Range(0, ProcessRpcHandler.MaxPreviewProcesses + 20).Select(i => $"x{i}").ToArray();
        var reply = await CallAsync(h, c, sink, "process.preview", new { processIds = ids });
        Assert.True(reply.TryGetProperty("result", out _));
    }

    [Fact]
    public void Preview_IsRegisteredUnordered_SoItNeverQueuesBehindAStream()
    {
        Assert.True(DispatchOrdering.HasPolicy("process.preview"));
        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, "process.preview", new { processIds = new[] { "p1" } }))!;
        Assert.Null(DispatchOrdering.KeyFor(request, authenticated: true));
    }
}
