using System.Collections.Concurrent;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Lineage;

/// <summary>
/// Parent/child lifetimes for report-to links (<c>ProcessRpcHandler.Lineage</c>): a child spawned with
/// <c>endWithParent</c> is ended when its PROVEN parent leaves the index — by exit, by <c>process.kill</c>
/// or by the sweep — and a chain ends link by link; the default and unproven links never end anything.
/// A linked child that enters needs-input mails its parent once per wait.
/// </summary>
public class ChildLifetimeTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    /// <summary>A terminal that stays quiet until killed, then reports exit code 0.</summary>
    private sealed class QuietPty : IPtyConnection
    {
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public QuietPty() => ReaderStream = new Reader(_killed.Task);
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => _killed.Task.IsCompleted;
        public void Kill() => _killed.TrySetResult();
        public void Resize(int c, int r) { }
        public void Dispose() => _killed.TrySetResult();

        private sealed class Reader(Task killed) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await killed.WaitAsync(ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private sealed class Rig
    {
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly OperationStore Operations = new();
        public readonly ProcessRpcHandler Processes;
        public readonly MessageRpcHandler Messages;
        public readonly ServerClient Client;
        public readonly Dictionary<string, (ManagedProcess Process, QuietPty Pty)> All = new();

        public Rig()
        {
            Processes = new ProcessRpcHandler(new(), Clients, operations: Operations);
            Messages = new MessageRpcHandler(Processes);
            Client = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });
            Clients[Client.Id] = Client;
        }

        /// <param name="exitsThroughHandler">False: its exit is reported to nobody, so only the sweep retires it.</param>
        public ManagedProcess Add(string id, bool exitsThroughHandler = true)
        {
            var pty = new QuietPty();
            var process = new ManagedProcess(new ProcessModel
            {
                Id = id, SessionManagerId = "sm-1", Kind = ProcessKind.Pty, Command = id, Name = id,
                StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
            }, pty, exitsThroughHandler ? Processes.OnProcessExited : null);
            process.ProcessTable = () => [];
            process.AttachAndStartReading(null);
            Processes.SeedProcessForTest(process);
            Processes.SeedOwnerForTest(id, Client.Id);
            var pane = Processes.Panes.Allocate();
            Processes.Panes.Bind(id, pane, pane, title: id);
            Operations.Begin("process", id, "sm-1", id);
            All[id] = (process, pty);
            return process;
        }

        public string PaneOf(string id) =>
            Processes.Panes.TryGet(id, out var p) ? PaneRegistry.PaneId(p.Number) : throw new InvalidOperationException(id);

        /// <summary>Links <paramref name="child"/> to <paramref name="parent"/> as the parent's own spawn would.</summary>
        public void Link(string child, string parent, bool endWithParent, string? spawner = null)
        {
            var decision = Processes.DecideLink(parent, new Caller(spawner ?? parent, false), endWithParent);
            Assert.Null(decision.Refusal);
            Processes.RecordLink(child, child, decision);
        }

        public bool Live(string id) => All[id].Process.Model.State != ProcessModelState.Exited;

        public async Task WaitExitedAsync(string id)
        {
            var deadline = DateTime.UtcNow + Bound;
            while (Live(id) || !All[id].Process.ExitReported)
            {
                if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"{id} did not exit");
                await Task.Delay(10);
            }
        }

        /// <summary>The exit's retirement (operation record) is done; the next step after the process's own exit.</summary>
        public async Task WaitRetiredAsync(string id)
        {
            var deadline = DateTime.UtcNow + Bound;
            while (Operations.Get(OperationStore.IdForProcess(id)) is not { IsDone: true })
            {
                if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"{id} was not retired");
                await Task.Delay(10);
            }
        }

        public async Task KillByRpcAsync(string id)
        {
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.kill", new { processId = id }))!;
            await Processes.HandleAsync("process.kill", Client, request, CancellationToken.None).WaitAsync(Bound);
        }

        public IReadOnlyList<ProcessMailboxes.Message> Mail(string id) =>
            Messages.Mailboxes.ReceiveAsync(PaneOf(id), 50, peek: true, TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult();
    }

    // ---- end with parent ------------------------------------------------------------------------

    [Fact]
    public async Task ParentExit_EndsAnEndWithParentChild_AndRecordsWhy()
    {
        var rig = new Rig();
        rig.Add("lead");
        rig.Add("kid");
        rig.Link("kid", "lead", endWithParent: true);
        var leadPane = rig.PaneOf("lead");

        rig.All["lead"].Pty.Kill();

        await rig.WaitExitedAsync("kid");
        await rig.WaitRetiredAsync("kid");
        Assert.Equal(leadPane, rig.Operations.Get(OperationStore.IdForProcess("kid"))!.EndedWithParent);
        // The parent ended on its own: nothing says it was ended with anyone.
        Assert.Null(rig.Operations.Get(OperationStore.IdForProcess("lead"))!.EndedWithParent);
    }

    [Fact]
    public async Task ParentKilled_EndsTheChild()
    {
        var rig = new Rig();
        rig.Add("lead");
        rig.Add("kid");
        rig.Link("kid", "lead", endWithParent: true);

        await rig.KillByRpcAsync("lead");

        await rig.WaitExitedAsync("kid");
    }

    [Fact]
    public async Task ParentSwept_EndsTheChild()
    {
        var rig = new Rig();
        // Its exit reaches nobody, as for a process disposed with its swept manager: only the sweep retires it.
        rig.Add("lead", exitsThroughHandler: false);
        rig.Add("kid");
        rig.Link("kid", "lead", endWithParent: true);
        rig.All["lead"].Pty.Kill();
        await rig.WaitExitedAsync("lead");
        Assert.True(rig.Live("kid")); // exited but still indexed: not gone yet

        Assert.Equal(1, rig.Processes.PruneExitedProcesses());

        await rig.WaitExitedAsync("kid");
    }

    [Fact]
    public async Task Chain_EndsLinkByLink()
    {
        var rig = new Rig();
        rig.Add("lead");
        rig.Add("kid");
        rig.Add("grandkid");
        rig.Link("kid", "lead", endWithParent: true);
        rig.Link("grandkid", "kid", endWithParent: true);
        var kidPane = rig.PaneOf("kid");

        rig.All["lead"].Pty.Kill();

        await rig.WaitExitedAsync("kid");
        await rig.WaitExitedAsync("grandkid");
        await rig.WaitRetiredAsync("grandkid");
        Assert.Equal(kidPane, rig.Operations.Get(OperationStore.IdForProcess("grandkid"))!.EndedWithParent);
    }

    [Fact]
    public async Task DefaultLink_AndUnprovenLink_NeverEndAChild()
    {
        var rig = new Rig();
        rig.Add("lead");
        rig.Add("bound");      // the control: proven, endWithParent
        rig.Add("default");    // proven, flag absent
        rig.Add("unproven");   // named by another terminal: no proof
        rig.Add("other");
        rig.Link("bound", "lead", endWithParent: true);
        rig.Link("default", "lead", endWithParent: false);
        rig.Link("unproven", "lead", endWithParent: false, spawner: "other");
        // Even a decision that claims endWithParent over an unproven link records no end.
        rig.Processes.RecordLink("unproven", "x",
            new ProcessRpcHandler.LinkDecision("lead", "lead", Proven: false, EndWithParent: true, ParentLabel: "lead"));

        rig.All["lead"].Pty.Kill();

        // The ends start together in one pass over the parent's children: once the control has ended,
        // any other end would have started too.
        await rig.WaitExitedAsync("bound");
        Assert.True(rig.Live("default"));
        Assert.True(rig.Live("unproven"));
        Assert.True(rig.Live("other"));
    }

    [Fact]
    public void EndWithParent_IsRefused_WhenItCouldNotBeHonoured()
    {
        var rig = new Rig();
        rig.Add("lead");
        rig.Add("other");

        Assert.Equal("parent-gone", rig.Processes.DecideLink("p-gone", new Caller(null, true), endWithParent: true).Refusal);
        Assert.Equal("unproven-parent", rig.Processes.DecideLink("lead", new Caller("other", false), endWithParent: true).Refusal);
        Assert.Equal("no-parent", rig.Processes.DecideLink(null, new Caller(null, true), endWithParent: true).Refusal);
        // Without the flag the same links are allowed, as before: report-to never refused a spawn.
        Assert.Null(rig.Processes.DecideLink("p-gone", new Caller(null, true), endWithParent: false).Refusal);
        Assert.Null(rig.Processes.DecideLink(null, new Caller(null, true), endWithParent: false).ReportTo);
    }

    [Fact]
    public void EndWithParent_WithNoParentNamed_BindsToTheSpawner()
    {
        var rig = new Rig();
        rig.Add("lead");

        var decision = rig.Processes.DecideLink(null, new Caller("lead", false), endWithParent: true);

        Assert.Null(decision.Refusal);
        Assert.Equal("lead", decision.ReportTo);
        Assert.Equal("lead", decision.ParentPid);
        Assert.True(decision.Proven);
        Assert.Equal(rig.PaneOf("lead"), decision.ParentLabel);
    }

    [Fact]
    public async Task ParentGoneBetweenDecisionAndRecord_EndsTheChildAtOnce()
    {
        var rig = new Rig();
        rig.Add("lead");
        var decision = rig.Processes.DecideLink("lead", new Caller("lead", false), endWithParent: true);
        Assert.Null(decision.Refusal);
        rig.All["lead"].Pty.Kill();
        await rig.WaitRetiredAsync("lead");
        rig.Add("kid");

        rig.Processes.RecordLink("kid", "kid", decision);

        await rig.WaitExitedAsync("kid");
    }

    // ---- needs-input notes ----------------------------------------------------------------------

    [Fact]
    public void NeedsInput_MailsTheProvenParent_OncePerWait_AndRateLimited()
    {
        var rig = new Rig();
        rig.Add("lead");
        var kid = rig.Add("kid");
        rig.Link("kid", "lead", endWithParent: false);
        var publisher = new ActivityPublisher(rig.Processes, TimeSpan.FromHours(1));
        var t0 = DateTime.UtcNow;

        kid.ReportActivity(ActivityClassifier.NeedsInput, "Allow rm -rf build?", t0);
        publisher.Poll(t0);
        publisher.Poll(t0 + TimeSpan.FromSeconds(1)); // still the same wait: no second note

        var first = Assert.Single(rig.Mail("lead"));
        Assert.Equal("[op kid needs input] kid: Allow rm -rf build?", first.Text);
        Assert.Equal("kid", first.From.ProcessId);

        // Answered, then waiting again inside the spacing: held, not dropped.
        kid.ReportActivity(ActivityClassifier.Working, null, t0 + TimeSpan.FromSeconds(2));
        publisher.Poll(t0 + TimeSpan.FromSeconds(2));
        kid.ReportActivity(ActivityClassifier.NeedsInput, "Allow push?", t0 + TimeSpan.FromSeconds(3));
        publisher.Poll(t0 + TimeSpan.FromSeconds(3));
        Assert.Single(rig.Mail("lead"));

        publisher.Poll(t0 + ProcessRpcHandler.MinAttentionNoteSpacing + TimeSpan.FromSeconds(1));
        Assert.Equal(2, rig.Mail("lead").Count);
        Assert.EndsWith("Allow push?", rig.Mail("lead")[1].Text);
    }

    [Fact]
    public void NeedsInput_SendsNothing_ForAnUnlinkedOrUnprovenChild()
    {
        var rig = new Rig();
        rig.Add("lead");
        rig.Add("other");
        var loner = rig.Add("loner");
        var named = rig.Add("named");
        rig.Link("named", "lead", endWithParent: false, spawner: "other");
        var publisher = new ActivityPublisher(rig.Processes, TimeSpan.FromHours(1));
        var t0 = DateTime.UtcNow;

        loner.ReportActivity(ActivityClassifier.NeedsInput, "?", t0);
        named.ReportActivity(ActivityClassifier.NeedsInput, "?", t0);
        publisher.Poll(t0);

        Assert.Empty(rig.Mail("lead"));
        Assert.Empty(rig.Mail("other"));
    }
}
