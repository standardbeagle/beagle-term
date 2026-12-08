using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
    public async Task ListActivity_DescribesEachTerminal_AsThePushWould_SoAReloadedPageCanSeedItsRows()
    {
        // A page that reloads keeps the GUI's bridge, which the daemon already told: it is not pushed an idle
        // terminal's state again. The listing is what it fills its rows from, so it must say what the push says.
        var (h, proc, c, sink) = Rig();
        proc.OnOscForTest("0;\u2733 beagle-term-private");
        proc.OnOscForTest("1337;BeagleStatus=reviewing PR 122");
        proc.OnOscForTest("9;4;1;40");
        proc.OnOscForTest("1337;SetUserVar=branch=" + Convert.ToBase64String(Encoding.UTF8.GetBytes("fix/labels")));

        var reply = await CallAsync(h, c, sink, "process.listActivity", new { });
        var row = reply.GetProperty("result").GetProperty("processes")[0];
        Assert.Equal("beagle-term-private", row.GetProperty("title").GetString());
        Assert.Equal("reviewing PR 122", row.GetProperty("status").GetString());
        Assert.Equal(40, row.GetProperty("progress").GetInt32());
        Assert.Equal("normal", row.GetProperty("progressState").GetString());
        Assert.Equal("fix/labels", row.GetProperty("userVars").GetProperty("branch").GetString());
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

    // process.waitActivity: the daemon owns the wait - which words are states, that a terminal no
    // longer live has exited, after-change - which beaglectl used to decide by polling listActivity.

    private static Task<JsonElement> StartWait(ProcessRpcHandler h, ServerClient c, MemoryStream sink, object args)
    {
        h.ActivityWaitPoll = TimeSpan.FromMilliseconds(5);
        return CallAsync(h, c, sink, "process.waitActivity", args);
    }

    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task WaitActivity_ReachesAStateGivenInAnAlias_AndReturnsTheRow()
    {
        var (h, proc, c, sink) = Rig();
        proc.ReportActivity(ActivityClassifier.NeedsInput, null, DateTime.UtcNow);
        var reply = await StartWait(h, c, sink, new { processId = "p1", until = "blocked" }).WaitAsync(Bound);
        var result = reply.GetProperty("result");
        Assert.Equal("reached", result.GetProperty("outcome").GetString());
        Assert.Equal("needs-input", result.GetProperty("process").GetProperty("state").GetString());
    }

    [Fact]
    public async Task WaitActivity_AnUnknownId_IsNotFound_AndABadStateIsRejected()
    {
        var (h, _, c, sink) = Rig();
        var reply = await StartWait(h, c, sink, new { processId = "ghost", until = "idle" }).WaitAsync(Bound);
        Assert.Equal("not-found", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        reply = await StartWait(h, c, sink, new { processId = "p1", until = "sideways" }).WaitAsync(Bound);
        Assert.True(reply.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task WaitActivity_AfterChange_IgnoresTheStateItStartedIn()
    {
        var (h, proc, c, sink) = Rig();
        proc.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var wait = StartWait(h, c, sink, new { processId = "p1", until = "idle", afterChange = true });
        await Task.Delay(50);
        Assert.False(wait.IsCompleted, "still idle from before the prompt: an after-change wait must not count it");
        proc.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        proc.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var reply = await wait.WaitAsync(Bound);
        Assert.Equal("reached", reply.GetProperty("result").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task WaitActivity_ATerminalThatEnds_IsExitedForAnExitedWait_AndAnErrorForAnyOther()
    {
        var (h, proc, c, sink) = Rig();
        proc.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var wait = StartWait(h, c, sink, new { processId = "p1", until = "idle" });
        await Task.Delay(30);
        proc.Model.State = ProcessModelState.Exited;
        var reply = await wait.WaitAsync(Bound);
        Assert.Equal("exited", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        reply = await StartWait(h, c, sink, new { processId = "p1", until = "exited" }).WaitAsync(Bound);
        var result = reply.GetProperty("result");
        Assert.Equal("reached", result.GetProperty("outcome").GetString());
        // No row once it has exited (the protocol leaves a null out).
        Assert.True(!result.TryGetProperty("process", out var row) || row.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task WaitActivity_IsWokenByAnEventAboutItsProcess_NotOnlyByThePoll()
    {
        var (h, proc, c, sink) = Rig();
        var bus = new BeagleTerm.SessionServer.Events.EventBus();
        h.Bus = bus;
        proc.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        h.ActivityWaitPoll = TimeSpan.FromHours(1);     // the poll would never come round within the test
        var wait = CallAsync(h, c, sink, "process.waitActivity", new { processId = "p1", until = "idle" });
        await Task.Delay(50);

        proc.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        bus.Emit(BeagleTerm.SessionServer.Events.EventTypes.ProcessState, new BeagleTerm.SessionServer.Events.EventSubject("p1"));

        var reply = await wait.WaitAsync(Bound);
        Assert.Equal("reached", reply.GetProperty("result").GetProperty("outcome").GetString());
    }

    // process.tag: labels the tag: selector picks events by (docs/design/process-model §4.2).

    [Fact]
    public async Task Tag_AddsRemovesAndClears_InOrder_AndListActivityShowsThem()
    {
        var (h, _, c, sink) = Rig();
        var reply = await CallAsync(h, c, sink, "process.tag", new { processId = "p1", add = new[] { "team:refactor", "role:tester", "team:refactor" } });
        Assert.Equal(["team:refactor", "role:tester"], reply.GetProperty("result").GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        reply = await CallAsync(h, c, sink, "process.tag", new { processId = "p1", remove = new[] { "team:refactor" }, add = new[] { "role:lead" } });
        Assert.Equal(["role:tester", "role:lead"], reply.GetProperty("result").GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        reply = await CallAsync(h, c, sink, "process.listActivity", new { });
        var row = reply.GetProperty("result").GetProperty("processes")[0];
        Assert.Equal(2, row.GetProperty("tags").GetArrayLength());

        reply = await CallAsync(h, c, sink, "process.tag", new { processId = "p1", clear = true, add = new[] { "solo" } });
        Assert.Equal(["solo"], reply.GetProperty("result").GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task Tag_RefusesABadTag_TooMany_AndAProcessThatIsNotLive()
    {
        var (h, _, c, sink) = Rig();
        var reply = await CallAsync(h, c, sink, "process.tag", new { processId = "p1", add = new[] { "has space" } });
        Assert.Equal("bad-tags", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        reply = await CallAsync(h, c, sink, "process.tag", new { processId = "p1", add = Enumerable.Range(0, ProcessRpcHandler.MaxTags + 1).Select(i => "t" + i).ToArray() });
        Assert.True(reply.TryGetProperty("error", out _));

        reply = await CallAsync(h, c, sink, "process.tag", new { processId = "ghost", add = new[] { "x" } });
        Assert.Equal("not-found", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ATaggedProcess_ExitEvent_CarriesItsTags_ForATagSelector_AndTheTagsGoWithIt()
    {
        var (h, _, c, sink) = Rig();
        var bus = new BeagleTerm.SessionServer.Events.EventBus();
        h.Bus = bus;
        await CallAsync(h, c, sink, "process.tag", new { processId = "p1", add = new[] { "team:refactor" } });

        h.OnProcessExited("sm", "p1", 0);

        var (filter, _) = BeagleTerm.SessionServer.Events.EventFilter.Parse(["tag:team:refactor"], ["process.exited"]);
        var exited = Assert.Single(bus.Recent(filter!));
        Assert.Equal("p1", exited.Subject.ProcessId);
        Assert.Empty(h.TagsOf("p1"));
    }

    [Fact]
    public async Task Tags_AreMirroredOntoTheDesktopRow_AndARowBoundToANewProcessGivesThemBack()
    {
        var path = TempStore.Migrated(Path.Combine(Path.GetTempPath(), "beagle-tags-" + Guid.NewGuid().ToString("N") + ".db"));
        try
        {
            // A previous daemon's record: the row was bound to p0, which carried team:refactor.
            using (var before = new BeagleTerm.Store.SessionStore(path))
            {
                var layout = new BeagleTerm.Layout.LayoutService(before);
                layout.CreateDesktop("work", "d1");
                layout.AddProcess("d1", new BeagleTerm.Store.DesktopProcess
                {
                    Id = "tile", DesktopId = "d1", Name = "sleep", Type = "pty", CreatedAt = DateTime.UtcNow,
                    DaemonProcessId = "p0", Tags = ["team:refactor"],
                });
            }

            // This daemon: the restart's new process p1 is bound to the row, and gets its tags.
            var (h, _, c, sink) = Rig();
            using var store = new BeagleTerm.Store.SessionStore(path);
            var after = new BeagleTerm.Layout.LayoutService(store);
            h.MirrorTagsOnto(after);
            after.UpdateProcess("tile", daemonProcessId: "p1");
            Assert.Equal(["team:refactor"], h.TagsOf("p1"));

            // A tag added now is recorded on the row, which is what the next restart reads.
            await CallAsync(h, c, sink, "process.tag", new { processId = "p1", add = new[] { "role:tester" } });
            using var reread = new BeagleTerm.Store.SessionStore(path);
            Assert.Equal(["team:refactor", "role:tester"], reread.GetDesktopProcess("tile")!.Tags);

            // A re-add from the window (a rename, a move) does not carry tags and does not lose them.
            after.AddProcess("d1", new BeagleTerm.Store.DesktopProcess { Id = "tile", DesktopId = "d1", Name = "renamed", Type = "pty", CreatedAt = DateTime.UtcNow });
            Assert.Equal(["team:refactor", "role:tester"], after.GetLayout().Desktops.Single(d => d.Id == "d1").Processes.Single().Tags);
        }
        finally
        {
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                try { File.Delete(f); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task WaitActivity_IsBounded_AndTimesOutWithTheCurrentRow()
    {
        var (h, proc, c, sink) = Rig();
        proc.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var reply = await StartWait(h, c, sink, new { processId = "p1", until = "idle", timeoutMs = 40 }).WaitAsync(Bound);
        var result = reply.GetProperty("result");
        Assert.Equal("timed-out", result.GetProperty("outcome").GetString());
        Assert.Equal("working", result.GetProperty("process").GetProperty("state").GetString());
    }

    [Fact]
    public void WaitActivity_IsUnordered_SoItNeverHoldsTheProcessesInputChain()
    {
        Assert.True(DispatchOrdering.HasPolicy("process.waitActivity"));
        var request = JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(1, "process.waitActivity", new { processId = "p1", until = "idle" }))!;
        Assert.Null(DispatchOrdering.KeyFor(request, authenticated: true));
    }
}
