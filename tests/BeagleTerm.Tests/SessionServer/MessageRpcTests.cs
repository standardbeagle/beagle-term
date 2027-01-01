using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// <c>msg.*</c> — processes listing and messaging each other through the daemon. The rig is a lead
/// pane and a teammate pane in one window, held by a window client, plus a pipes process (a /claude
/// chat) with no pane; <c>Cli</c> and <c>Other</c> are bctl connections.
/// </summary>
public partial class MessageRpcTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    /// <summary>A terminal that stays quiet until killed; what is typed into it lands in <see cref="Typed"/>.</summary>
    private sealed class QuietPty : IPtyConnection
    {
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _writes = new();
        public QuietPty() => ReaderStream = new Reader(_killed.Task);
        public Stream ReaderStream { get; }
        public Stream WriterStream => _writes;
        public string Typed => Encoding.UTF8.GetString(_writes.ToArray());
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

    private sealed record Peer(ServerClient Client, MemoryStream Sink);

    private sealed class Rig
    {
        public required ProcessRpcHandler Processes { get; init; }
        public required MessageRpcHandler Handler { get; init; }
        public required Peer Window { get; init; }
        public required Peer Cli { get; init; }
        public required Peer Other { get; init; }
        public required ManagedProcess Lead { get; init; }
        public required ManagedProcess Mate { get; init; }
        public required ManagedProcess Chat { get; init; }
        public required QuietPty MatePty { get; init; }
        public required QuietPty LeadPty { get; init; }
        public required string LeadPane { get; init; }
        public required string MatePane { get; init; }
        public required string WindowId { get; init; }
    }

    private static Peer NewPeer(ConcurrentDictionary<string, ServerClient> clients)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        return new Peer(client, sink);
    }

    private static ManagedProcess NewProcess(string id, string command, QuietPty pty, bool hasScreen = true) =>
        new(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-7", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null, hasScreen: hasScreen);

    /// <param name="mateHeldByWindow">The window has the teammate's terminal attached (the usual case).</param>
    /// <param name="windowDeclared">The holder declared itself the user's window (as the GUI does).</param>
    /// <param name="ping">
    /// The idle mailbox ping is on (MessageRpcTests.Ping.cs). Off for every other test: a ping types into
    /// the teammate's terminal, and its token — process-wide, so any test may have issued it — makes the
    /// teammate eligible.
    /// </param>
    /// <param name="mateCommand">
    /// An agent whose questions the daemon can read and whose input box it does not ask for: the teammate draws no screen, and Claude
    /// Code without its box is typed nothing (MessageRpcTests.InputBox.cs). With "claude", draw one.
    /// </param>
    private static Rig NewRig(bool mateHeldByWindow = false, bool windowDeclared = false, bool ping = false, string mateCommand = "codex",
        ProcessMailboxes? mailboxes = null)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var processes = new ProcessRpcHandler(new(), clients);
        var callers = new CallerDirectory(clients);
        var window = NewPeer(clients);
        window.Client.Callers = callers;
        if (windowDeclared) Assert.True(window.Client.TryDeclareWindow());

        var leadPty = new QuietPty();
        var lead = NewProcess("p-lead", "bash", leadPty);
        var matePty = new QuietPty();
        var mate = NewProcess("p-mate", mateCommand, matePty);
        var chat = NewProcess("p-chat", "claude", new QuietPty(), hasScreen: false);
        lead.AttachAndStartReading(null);
        mate.AttachAndStartReading(mateHeldByWindow ? window.Client : null);
        chat.AttachAndStartReading(null);
        foreach (var p in new[] { lead, mate, chat })
        {
            processes.SeedProcessForTest(p);
            processes.SeedOwnerForTest(p.Model.Id, window.Client.Id);
        }
        var leadNumber = processes.Panes.Allocate();
        processes.Panes.Bind("p-lead", leadNumber, leadNumber, title: "lead", cwd: "/work");
        var mateNumber = processes.Panes.Allocate();
        processes.Panes.Bind("p-mate", mateNumber, leadNumber, title: "reviewer", cwd: "/work");

        var desktops = new Dictionary<string, (string Id, string Name)> { ["p-lead"] = ("d1", "Main") };
        var handler = new MessageRpcHandler(processes, () => desktops, mailboxes);
        handler.Ping.Enabled = ping;
        return new Rig
        {
            Processes = processes,
            Handler = handler,
            Window = window, Cli = WithCallers(NewPeer(clients), callers), Other = WithCallers(NewPeer(clients), callers),
            Lead = lead, Mate = mate, Chat = chat, MatePty = matePty, LeadPty = leadPty,
            LeadPane = PaneRegistry.PaneId(leadNumber), MatePane = PaneRegistry.PaneId(mateNumber),
            WindowId = PaneRegistry.WindowId(leadNumber),
        };
    }

    private static Peer WithCallers(Peer p, CallerDirectory callers)
    {
        p.Client.Callers = callers;
        return p;
    }

    /// <summary>
    /// Sends from <paramref name="peer"/>. Cli and Other are bctl inside the terminal the request
    /// names in <c>from</c>/<c>as</c>, so they carry that terminal's token, as the real one does; the
    /// Window never carries one.
    /// </summary>
    private static async Task<JsonElement> CallAsync(Rig rig, Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        // msg.relay's `from` is an object (the window's relayed sender), never a claim of this caller's.
        var claimed = (node["from"] as System.Text.Json.Nodes.JsonValue ?? node["as"] as System.Text.Json.Nodes.JsonValue)?.GetValue<string>();
        if (peer != rig.Window && !node.ContainsKey(ProcessTokens.Param) && rig.Handler.Resolve(claimed) is { } self)
            node[ProcessTokens.Param] = ProcessTokens.Issue(self.Id);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!;
        await rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(peer.Sink.ToArray()).Split('\n')[0]).RootElement.Clone();
    }

    private static Task<JsonElement> CallAsync(Rig rig, string method, object args) => CallAsync(rig, rig.Cli, method, args);

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    private static string Reason(JsonElement reply) =>
        reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();

    private static async Task<JsonElement> NotificationAsync(Peer p, string method)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = Frames(p).FirstOrDefault(f => f.TryGetProperty("method", out var m) && m.GetString() == method);
            if (hit.ValueKind != JsonValueKind.Undefined) return hit.GetProperty("params");
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no {method} notification");
            await Task.Delay(10);
        }
    }

    private static JsonElement Delivery(JsonElement sendReply, string address) =>
        Result(sendReply).GetProperty("results").EnumerateArray().Single(d => d.GetProperty("address").GetString() == address);

    // ---- exit reports (op start --report-to) --------------------------------------------------

    [Fact]
    public async Task ExitReport_MailsTheParent_FromTheProcess_WithTheCodeCommandAndScreenEnd()
    {
        var rig = NewRig();
        Assert.NotNull(rig.Processes.ExitReported); // wired by the handler, or no exit is ever reported

        rig.Processes.ExitReported!(new ProcessRpcHandler.ExitReport(
            "p-mate", rig.MatePane, "claude", rig.LeadPane, "tman gate", 3, "building\n2 failed"));

        var messages = Result(await CallAsync(rig, "msg.recv", new { @as = rig.LeadPane }))
            .GetProperty("messages").EnumerateArray().ToList();
        var m = Assert.Single(messages);
        var text = m.GetProperty("text").GetString()!;
        Assert.StartsWith("[op p-mate exited 3] tman gate\n", text);
        Assert.EndsWith("2 failed", text);
        Assert.Equal(rig.MatePane, m.GetProperty("from").GetProperty("address").GetString());
    }

    /// <summary>
    /// The parent of an operation a server stop cut off is cut off too, and comes back later under another id: what became of
    /// the operation waits for it, and is delivered once. A parent nobody can bring back gets nothing.
    /// </summary>
    [Fact]
    public async Task ACutOffReport_WaitsForTheParentThatComesBack()
    {
        var rig = NewRig();
        using var dir = TestTempDir.Create("cut-off-report");
        var path = Path.Combine(dir.Path, BeagleTerm.SessionServer.Shutdown.ShutdownLedger.FileName);
        new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(path, "old").Record("stop",
            [new BeagleTerm.SessionServer.Shutdown.LedgerTerminal("p-was-lead", "working", "claude", "claude")]);
        rig.Processes.Ledger = new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(path, "new");

        foreach (var parent in new[] { "p-was-lead", "p-never-known" })
            rig.Processes.ExitReported!(new ProcessRpcHandler.ExitReport("p-op", null, "make", parent, "make test", 0, null) { CutOff = "It was not run again." });
        async Task<List<JsonElement>> MailAsync() =>
            [.. Result(await CallAsync(rig, "msg.recv", new { @as = rig.LeadPane, peek = true })).GetProperty("messages").EnumerateArray()];
        Assert.Empty(await MailAsync());

        rig.Processes.CameBack!("p-was-lead", rig.Processes.Panes.ResolveProcess(rig.LeadPane)!);
        rig.Processes.CameBack!("p-was-lead", rig.Processes.Panes.ResolveProcess(rig.LeadPane)!);
        Assert.Equal("[op p-op cut off] make test\nIt was not run again.", Assert.Single(await MailAsync()).GetProperty("text").GetString());
    }

    /// <summary>A message is never dropped without a word: who wrote to a process that ends first is told, once, and what it was.</summary>
    [Fact]
    public async Task ATerminalThatEndsWithUnreadMail_ItsSenderIsTold_Once()
    {
        var rig = NewRig();
        var sent = Result(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "run the tests" }));
        var id = sent.GetProperty("messageId").GetString()!;

        rig.MatePty.Kill();
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        List<JsonElement> told;
        while ((told = [.. Result(await CallAsync(rig, "msg.recv", new { @as = rig.LeadPane, peek = true })).GetProperty("messages").EnumerateArray()]).Count == 0)
        {
            Assert.True(DateTime.UtcNow < until, "the sender was never told");
            await Task.Delay(20);
        }

        await rig.Handler.SweepNeverTakenOverAsync(); // the next one finds nothing more to tell
        told = [.. Result(await CallAsync(rig, "msg.recv", new { @as = rig.LeadPane, peek = true })).GetProperty("messages").EnumerateArray()];
        var note = Assert.Single(told);
        Assert.Contains($"{id}: your message to p-mate was not read: that terminal ended first", note.GetProperty("text").GetString());
        Assert.Contains("run the tests", note.GetProperty("text").GetString());
    }

    /// <summary>It ends while its program is being handed the message: read if the reply was written, and told of only if it was not.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ATerminalThatEndsWhileItIsHandedItsMail_ItsSenderIsToldOnlyIfItWasNotRead(bool written, bool willAck)
    {
        var rig = NewRig();
        Result(await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "run the tests" }));
        var handed = await rig.Handler.Mailboxes.OfferAsync(rig.MatePane, 10, new(rig.Other.Client.Id, () => true), willAck, TimeSpan.Zero, CancellationToken.None);
        Assert.Single(handed);

        rig.MatePty.Kill();
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (rig.Handler.Mailboxes.HeldCount == 0)
        {
            Assert.True(DateTime.UtcNow < until, "the terminal never ended");
            await CallAsync(rig, "msg.directory", new { }); // any act looks who is gone
            await Task.Delay(10);
        }
        await rig.Handler.SweepNeverTakenOverAsync();
        async Task<int> ToldAsync() => Result(await CallAsync(rig, "msg.recv", new { @as = rig.LeadPane, peek = true })).GetProperty("messages").GetArrayLength();
        Assert.Equal(0, await ToldAsync()); // nobody can say yet

        if (!written) rig.Handler.Mailboxes.Release(rig.Other.Client.Id);
        else if (!willAck) rig.Handler.Mailboxes.Taken(rig.Other.Client.Id, handed);
        else // the terminal is gone, and with it what would prove the reader is its program
            Assert.Equal(1, Result(await CallAsync(rig, rig.Other, "msg.ack", new { @as = rig.MatePane, ids = new[] { handed[0].Id } })).GetProperty("acked").GetInt32());
        await rig.Handler.SweepNeverTakenOverAsync();
        while (rig.Handler.Mailboxes.HeldCount > 0)
        {
            Assert.True(DateTime.UtcNow < until, "the message is still held");
            await Task.Delay(10);
        }
        Assert.Equal(written ? 0 : 1, await ToldAsync());
    }

    [Fact]
    public async Task ExitReport_ToAParentThatIsGone_IsDropped()
    {
        var rig = NewRig();
        rig.Handler.DeliverExitReport(new ProcessRpcHandler.ExitReport("p-mate", null, "x", "p-nobody", "x", 0, null));

        var reply = await CallAsync(rig, "msg.directory", new { });
        Assert.All(Result(reply).GetProperty("processes").EnumerateArray(),
            r => Assert.Equal(0, r.TryGetProperty("unread", out var u) ? u.GetInt32() : 0));
    }

    [Fact]
    public void ExitReportText_KeepsTheEndOfALongScreen_AndTheHeadline()
    {
        var tail = new string('a', ProcessMailboxes.MaxTextChars) + "VERDICT";
        var text = MessageRpcHandler.ExitReportText(new ProcessRpcHandler.ExitReport("p1", null, "n", "p2", "make", 1, tail));
        Assert.StartsWith("[op p1 exited 1] make", text);
        Assert.EndsWith("VERDICT", text);
        Assert.True(text.Length <= ProcessMailboxes.MaxTextChars);
        Assert.Equal("[op p1 never started] make",
            MessageRpcHandler.ExitReportText(new ProcessRpcHandler.ExitReport("p1", null, "n", "p2", "make", -1, null, NeverRan: true)));
    }

    // ---- directory ----------------------------------------------------------------------------

    [Fact]
    public async Task Directory_ListsEveryLiveProcess_WithItsPaneWindowKindAndDesktop()
    {
        var rig = NewRig();
        var rows = Result(await CallAsync(rig, "msg.directory", new { })).GetProperty("processes").EnumerateArray().ToList();

        Assert.Equal(3, rows.Count);
        var lead = rows.Single(r => r.GetProperty("processId").GetString() == "p-lead");
        Assert.Equal(rig.LeadPane, lead.GetProperty("address").GetString());
        Assert.Equal(rig.WindowId, lead.GetProperty("windowId").GetString());
        Assert.Equal("pty", lead.GetProperty("kind").GetString());
        Assert.Equal("lead", lead.GetProperty("title").GetString());
        Assert.Equal("/work", lead.GetProperty("cwd").GetString());
        Assert.Equal("Main", lead.GetProperty("desktop").GetProperty("name").GetString());
        Assert.True(lead.GetProperty("accepts").GetProperty("mailbox").GetBoolean());

        var chat = rows.Single(r => r.GetProperty("processId").GetString() == "p-chat");
        Assert.Equal("p-chat", chat.GetProperty("address").GetString());
        Assert.Equal("pipes", chat.GetProperty("kind").GetString());
        Assert.False(chat.GetProperty("accepts").GetProperty("typed").GetBoolean());
        // The protocol drops null members, so a process with no pane has no paneId at all.
        Assert.True(!chat.TryGetProperty("paneId", out var pane) || pane.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Directory_SaysTypedIsAcceptedOnlyWhileATerminalWaitsOnInput()
    {
        var rig = NewRig();
        bool Typed(JsonElement d) => d.GetProperty("processes").EnumerateArray()
            .Single(r => r.GetProperty("processId").GetString() == "p-mate").GetProperty("accepts").GetProperty("typed").GetBoolean();

        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        Assert.False(Typed(Result(await CallAsync(rig, "msg.directory", new { }))));
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        Assert.True(Typed(Result(await CallAsync(rig, "msg.directory", new { }))));
    }

    [Fact]
    public async Task Directory_CountsUnreadMessages()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "one", from = rig.LeadPane }));
        var mate = Result(await CallAsync(rig, "msg.directory", new { })).GetProperty("processes").EnumerateArray()
            .Single(r => r.GetProperty("processId").GetString() == "p-mate");
        Assert.Equal(1, mate.GetProperty("unread").GetInt32());
    }

    // ---- mailbox ------------------------------------------------------------------------------

    [Fact]
    public async Task Mailbox_IsReadOnceByTheRecipient_AndNamesItsSender()
    {
        var rig = NewRig();
        var sent = Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "review PR 12", from = "p-lead" }));
        var id = sent.GetProperty("messageId").GetString();
        Assert.True(Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "and 13", from = "p-lead" }), rig.MatePane)
            .GetProperty("delivered").GetBoolean());

        var got = Result(await CallAsync(rig, rig.Other, "msg.recv", new { @as = "p-mate" }));
        var messages = got.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(["review PR 12", "and 13"], messages.Select(m => m.GetProperty("text").GetString()));
        Assert.Equal(id, messages[0].GetProperty("messageId").GetString());
        Assert.Equal(rig.LeadPane, messages[0].GetProperty("from").GetProperty("address").GetString());
        Assert.Equal("lead", messages[0].GetProperty("from").GetProperty("name").GetString());
        Assert.Equal(rig.MatePane, got.GetProperty("address").GetString());

        var again = Result(await CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane }));
        Assert.Empty(again.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task Mailbox_PeekKeepsMessages_AndAckRemovesOnlyTheNamedOnes()
    {
        var rig = NewRig();
        var first = Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "a" })).GetProperty("messageId").GetString();
        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "b" }));

        var peeked = Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane, peek = true }));
        Assert.Equal(2, peeked.GetProperty("messages").GetArrayLength());
        Assert.Equal(2, peeked.GetProperty("remaining").GetInt32());

        var acked = Result(await CallAsync(rig, "msg.ack", new { @as = rig.MatePane, ids = new[] { first } }));
        Assert.Equal(1, acked.GetProperty("acked").GetInt32());
        Assert.Equal(1, acked.GetProperty("remaining").GetInt32());
        var left = Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane }));
        Assert.Equal("b", left.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Mailbox_WaitingRecv_WakesWhenAMessageArrives()
    {
        var rig = NewRig();
        var waiting = CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane, waitMs = 60_000 });
        Assert.False(waiting.IsCompleted);

        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "wake up" }));
        var got = Result(await waiting.WaitAsync(Bound));
        Assert.Equal("wake up", got.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Mailbox_WaitingRecv_ReturnsEmptyOnTimeout()
    {
        var rig = NewRig();
        var got = Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane, waitMs = 50 }).WaitAsync(Bound));
        Assert.Empty(got.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task Mailbox_TellsTheWindowHoldingTheRecipient()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", from = rig.LeadPane }));
        var note = await NotificationAsync(rig.Window, "process.message");
        Assert.Equal("p-mate", note.GetProperty("toProcessId").GetString());
        Assert.Equal("hi", note.GetProperty("text").GetString());
        Assert.Equal("mailbox", note.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task Mailbox_RefusesWhenFull_RatherThanDroppingWhatWasSent()
    {
        var rig = NewRig();
        for (var i = 0; i < ProcessMailboxes.MaxMessagesPerMailbox; i++)
            Result(await CallAsync(rig, "msg.send", new { to = "p-chat", text = "x" }));
        var refused = Delivery(await CallAsync(rig, "msg.send", new { to = "p-chat", text = "one too many" }), "p-chat");
        Assert.False(refused.GetProperty("delivered").GetBoolean());
        Assert.Equal("mailbox-full", refused.GetProperty("reason").GetString());

        var first = Result(await CallAsync(rig, "msg.recv", new { @as = "p-chat", max = 1 }));
        Assert.Equal("x", first.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Mailbox_OfAnExitedProcess_IsDropped()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, "msg.send", new { to = "p-chat", text = "lost" }));
        rig.Chat.Model.State = ProcessModelState.Exited;
        Result(await CallAsync(rig, "msg.directory", new { }));
        Assert.Equal(0, rig.Handler.Mailboxes.Count("p-chat"));
        Assert.Equal(0, rig.Handler.Mailboxes.TotalChars);
        Assert.Equal("no-identity", Reason(await CallAsync(rig, "msg.recv", new { @as = "p-chat" })));
    }

    // ---- addressing ---------------------------------------------------------------------------

    [Fact]
    public async Task WindowBroadcast_ReachesTheTeam_ButNotTheSender()
    {
        var rig = NewRig();
        var sent = Result(await CallAsync(rig, "msg.send", new { to = rig.WindowId, text = "standup", from = rig.LeadPane }));
        var addresses = sent.GetProperty("results").EnumerateArray().Select(d => d.GetProperty("address").GetString()).ToList();
        Assert.Equal([rig.MatePane], addresses);
    }

    [Fact]
    public async Task Everyone_ReachesPipesProcessesToo()
    {
        var rig = NewRig();
        var sent = Result(await CallAsync(rig, "msg.send", new { to = "*", text = "all hands", from = rig.LeadPane }));
        var addresses = sent.GetProperty("results").EnumerateArray().Select(d => d.GetProperty("address").GetString()).Order().ToList();
        Assert.Equal(new[] { rig.MatePane, "p-chat" }.Order(), addresses);
    }

    [Fact]
    public async Task ANameAddressesTheOneProcessWithIt_AndAnAmbiguousNameIsRefused()
    {
        var rig = NewRig(mateCommand: "claude");
        Assert.True(Delivery(await CallAsync(rig, "msg.send", new { to = "Reviewer", text = "hi" }), rig.MatePane)
            .GetProperty("delivered").GetBoolean());

        // Both the teammate pane and the chat run `claude`.
        var refused = await CallAsync(rig, "msg.send", new { to = "claude", text = "hi" });
        Assert.Equal("ambiguous", Reason(refused));
        Assert.Equal(2, refused.GetProperty("error").GetProperty("data").GetProperty("candidates").GetArrayLength());
    }

    [Theory]
    [InlineData("nobody", "no-recipient")]
    [InlineData("devbox/%4", "no-window")] // another host's address, and no window to relay it
    [InlineData("@99", "no-recipient")]
    public async Task AnAddressThatNamesNothingHereIsRefused(string to, string reason)
    {
        var rig = NewRig();
        Assert.Equal(reason, Reason(await CallAsync(rig, "msg.send", new { to, text = "hi" })));
    }

    [Fact]
    public async Task ASenderThatIsNotALiveProcessIsRefused()
    {
        var rig = NewRig();
        Assert.Equal("no-identity", Reason(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", from = "%999" })));
    }

    // ---- caller identity ----------------------------------------------------------------------

    [Fact]
    public async Task AClaimedFrom_WithoutAToken_IsRefused_NotBelieved()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Window, "msg.send", new { to = rig.MatePane, text = "hi", from = rig.LeadPane });
        Assert.Equal("no-identity", Reason(reply));
        Assert.Equal(0, rig.Handler.Mailboxes.Count(rig.MatePane));
    }

    [Fact]
    public async Task AClaimedFrom_NamingAnotherTerminal_IsRefused()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "msg.send", new
        {
            to = rig.MatePane, text = "hi", from = rig.LeadPane, callerToken = ProcessTokens.Issue("p-chat"),
        });
        Assert.Equal("not-you", Reason(reply));
    }

    [Fact]
    public async Task TheTokenAlone_NamesTheSender()
    {
        var rig = NewRig();
        var sent = Result(await CallAsync(rig, rig.Cli, "msg.send", new
        {
            to = rig.MatePane, text = "hi", callerToken = ProcessTokens.Issue("p-lead"),
        }));
        Assert.Equal(rig.LeadPane, sent.GetProperty("from").GetProperty("address").GetString());
    }

    [Fact]
    public async Task AnotherTerminalsMailbox_CannotBeRead_ByNamingIt()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "secret", from = rig.LeadPane }));
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Window, "msg.recv", new { @as = rig.MatePane })));
        Assert.Equal("not-you", Reason(await CallAsync(rig, rig.Cli, "msg.recv",
            new { @as = rig.MatePane, callerToken = ProcessTokens.Issue("p-lead") })));
        Assert.Equal(1, rig.Handler.Mailboxes.Count(rig.MatePane));
    }

    [Fact]
    public async Task TheUsersWindow_MayReadAnyTerminalsMailbox()
    {
        var rig = NewRig(windowDeclared: true);
        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", from = rig.LeadPane }));
        var got = Result(await CallAsync(rig, rig.Window, "msg.recv", new { @as = rig.MatePane }));
        Assert.Equal("hi", got.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Typed_IntoAUserHeldTerminal_FromItsOwnTeam_IsDelivered()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed", from = rig.LeadPane }), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
    }

    [Fact]
    public async Task Typed_IntoAUserHeldTerminal_FromAStranger_IsRefused_AndTheWindowsIdIsNoBypass()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var refused = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed", from = "p-chat" }), rig.MatePane);
        Assert.Equal("user-held", refused.GetProperty("reason").GetString());
        Assert.False(refused.TryGetProperty("holderClientId", out var h) && h.ValueKind == JsonValueKind.String);

        // Naming the window's id asks the user; with no way to ask here, that is no.
        var forced = Delivery(await CallAsync(rig, "msg.send",
            new { to = rig.MatePane, text = "hi", mode = "typed", from = "p-chat", force = new[] { rig.Window.Client.Id } }), rig.MatePane);
        Assert.Equal("user-no-answer", forced.GetProperty("reason").GetString());
        Assert.Equal("", rig.MatePty.Typed);
    }

    [Fact]
    public async Task AnAnonymousSenderIsTheConnection()
    {
        var rig = NewRig();
        var sent = Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi" }));
        Assert.Equal("client:" + rig.Cli.Client.Id, sent.GetProperty("from").GetProperty("address").GetString());
    }

    [Fact]
    public async Task AMessageOverTheLimitIsRefusedBeforeItIsStored()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = new string('x', ProcessMailboxes.MaxTextChars + 1) });
        Assert.Equal("too-large", Reason(reply));
        Assert.Equal(0, rig.Handler.Mailboxes.TotalChars);
    }

    [Fact]
    public async Task AReplyWithNoRecipientGoesBackToTheSender_InTheSameThread()
    {
        var rig = NewRig();
        var question = Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "ready?", from = rig.LeadPane }));
        var id = question.GetProperty("messageId").GetString();

        var answer = Result(await CallAsync(rig, rig.Other, "msg.send", new { replyTo = id, text = "yes", from = rig.MatePane }));
        Assert.Equal(id, answer.GetProperty("thread").GetString());
        Assert.Equal(rig.LeadPane, answer.GetProperty("results")[0].GetProperty("address").GetString());

        var got = Result(await CallAsync(rig, "msg.recv", new { @as = rig.LeadPane })).GetProperty("messages")[0];
        Assert.Equal(id, got.GetProperty("replyTo").GetString());
        Assert.Equal(id, got.GetProperty("thread").GetString());
    }

    [Fact]
    public async Task AReplyToAMessageFromBeforeARestart_IsRefused_NeverRoutedToWhoeverSentTheNewDaemonsMessageOfTheSameNumber()
    {
        // The daemon before a live upgrade: the lead asks the mate something.
        var before = NewRig();
        var question = Result(await CallAsync(before, "msg.send", new { to = before.MatePane, text = "ready?", from = before.LeadPane }));
        var oldId = question.GetProperty("messageId").GetString()!;

        // The daemon after it (a new store, the same terminals): the mate's first message in it is about something else.
        var after = NewRig();
        var unrelated = Result(await CallAsync(after, after.Other, "msg.send", new { to = after.MatePane, text = "note to self", from = after.MatePane }));
        Assert.NotEqual(oldId, unrelated.GetProperty("messageId").GetString());

        // The mate answers the question it read before the upgrade, by its id alone.
        var reply = await CallAsync(after, after.Other, "msg.send", new { replyTo = oldId, text = "yes", from = after.MatePane });
        Assert.Equal("no-recipient", Reason(reply));
        Assert.Equal(1, after.Handler.Mailboxes.Count(after.MatePane));   // only the note: the answer did not land on the mate
        Assert.Equal(0, after.Handler.Mailboxes.Count(after.LeadPane));
        Assert.Null(after.Handler.Mailboxes.Receipts(oldId));
    }

    [Fact]
    public async Task Directory_MarksTheCallersOwnRow_FromItsToken_AndNoRowForAnUnprovenCaller()
    {
        var rig = NewRig();
        var mine = Result(await CallAsync(rig, "msg.directory",
            new Dictionary<string, object> { [ProcessTokens.Param] = ProcessTokens.Issue("p-mate") }));
        var you = mine.GetProperty("processes").EnumerateArray()
            .Where(r => r.GetProperty("you").GetBoolean()).Select(r => r.GetProperty("processId").GetString()).ToList();
        Assert.Equal(["p-mate"], you);

        // No token: nobody's row is "you", whatever the client might believe about itself.
        var anon = Result(await CallAsync(rig, "msg.directory", new { }));
        Assert.DoesNotContain(anon.GetProperty("processes").EnumerateArray(), r => r.GetProperty("you").GetBoolean());
    }

    // ---- typed --------------------------------------------------------------------------------

    [Fact]
    public async Task Typed_IntoAnIdleTerminal_TypesOneSanitisedLineWithAHeader_AndPressesEnter()
    {
        var rig = NewRig();
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var reply = await CallAsync(rig, "msg.send",
            new { to = rig.MatePane, text = "please\nreview\u001b[31m now\u0003", mode = "typed", from = rig.LeadPane });

        var d = Delivery(reply, rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        var id = Result(reply).GetProperty("messageId").GetString();
        Assert.Equal($"[from {rig.LeadPane} lead | {id}] please review[31m now\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_WithoutSubmit_DoesNotPressEnter()
    {
        var rig = NewRig();
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "draft", mode = "typed", submit = false }));
        Assert.EndsWith("draft", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_IsRefusedWhileTheTerminalIsBusy_UnlessInterrupting()
    {
        var rig = NewRig();
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var busy = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed" }), rig.MatePane);
        Assert.False(busy.GetProperty("delivered").GetBoolean());
        Assert.Equal("busy", busy.GetProperty("reason").GetString());
        Assert.Equal("working", busy.GetProperty("state").GetString());
        Assert.Equal("", rig.MatePty.Typed);

        var forced = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed", interrupt = true }), rig.MatePane);
        Assert.True(forced.GetProperty("delivered").GetBoolean());
        Assert.Contains("hi\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_IntoAPipesProcess_IsRefused()
    {
        var rig = NewRig();
        var d = Delivery(await CallAsync(rig, "msg.send", new { to = "p-chat", text = "hi", mode = "typed", interrupt = true }), "p-chat");
        Assert.Equal("no-terminal", d.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Typed_FromItsOwnTeam_IntoAnAgentHeldTerminal_IsDelivered_WithoutNamingTheHolder()
    {
        // The holder is a plain client (not a declared window): another agent's attach. The lead is in
        // the mate's tmux session, so the daemon lets it type — as process.input does — and no client
        // has to echo the holder id back to get past it.
        var rig = NewRig(mateHeldByWindow: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed", from = rig.LeadPane }), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.Contains("hi\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_RespectsTheHolder_AndARetryNamingItKeepsTheMessageId()
    {
        // p-chat is in no session with the mate and has no report-to link: a stranger.
        var rig = NewRig(mateHeldByWindow: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var first = await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed", from = "p-chat" });
        var refused = Delivery(first, rig.MatePane);
        Assert.Equal("held", refused.GetProperty("reason").GetString());
        var holder = refused.GetProperty("holderClientId").GetString();
        Assert.Equal(rig.Window.Client.Id, holder);
        Assert.Equal("", rig.MatePty.Typed);

        // A boolean force is not consent (OwnershipGuard's rule).
        var boolForce = Delivery(await CallAsync(rig, "msg.send",
            new { to = rig.MatePane, text = "hi", mode = "typed", force = true }), rig.MatePane);
        Assert.Equal("held", boolForce.GetProperty("reason").GetString());

        var id = Result(first).GetProperty("messageId").GetString();
        var retry = await CallAsync(rig, "msg.send",
            new { to = rig.MatePane, text = "hi", mode = "typed", from = "p-chat", force = new[] { holder }, retryOf = id });
        Assert.True(Delivery(retry, rig.MatePane).GetProperty("delivered").GetBoolean());
        Assert.Equal(id, Result(retry).GetProperty("messageId").GetString());
        // The sender is named as every surface names it (docs/design/terminal-names.md): a claude with no title is "Claude Code".
        Assert.StartsWith($"[from p-chat Claude Code | {id}] hi", rig.MatePty.Typed);
    }

    // ---- typed: the user's draft (UserDraft) ----------------------------------------------------

    private static FakeTimeProvider DraftClock(Rig rig)
    {
        var time = new FakeTimeProvider();
        rig.Mate.UseDraftForTest(new UserDraft(time));
        return time;
    }

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private static async Task<JsonElement> ProcessInputAsync(Rig rig, Peer peer, string data, string? asProcess = null)
    {
        peer.Sink.SetLength(0);
        var node = new System.Text.Json.Nodes.JsonObject { ["processId"] = "p-mate", ["data"] = B64(data) };
        if (asProcess is not null) node[ProcessTokens.Param] = ProcessTokens.Issue(asProcess);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(9, "process.input", node))!;
        await rig.Processes.HandleAsync("process.input", peer.Client, request, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(peer.Sink.ToArray()).Split('\n')[0]).RootElement.Clone();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // interrupt is about a busy program, not the user's line
    public async Task Typed_WaitsForTheUsersDraft_AndGoesInWhenTheySubmitIt(bool interrupt)
    {
        var rig = NewRig();
        var time = DraftClock(rig);
        rig.Mate.WriteInput(B64("half a thou"), fromUser: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var send = CallAsync(rig, "msg.send",
            new { to = rig.MatePane, text = "hi", mode = "typed", from = rig.LeadPane, interrupt });
        Assert.False(send.IsCompleted);
        Assert.Equal("half a thou", rig.MatePty.Typed);

        time.Advance(TimeSpan.FromSeconds(5));
        rig.Mate.Draft.ObserveUser("ght\r"u8); // the user's Enter (the program stays at its prompt)
        var d = Delivery(await send.WaitAsync(Bound), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.Equal(5000, d.GetProperty("waitedForDraftMs").GetInt64());
        Assert.False(d.TryGetProperty("draftExpired", out _));
        Assert.EndsWith("] hi\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_WithNoDraft_SaysNothingAboutWaiting()
    {
        var rig = NewRig();
        DraftClock(rig);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed" }), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.False(d.TryGetProperty("waitedForDraftMs", out _));
    }

    [Fact]
    public async Task Typed_AWalkedAwayDraft_IsTypedIntoOnceTheWindowPasses_AndTheReplySaysSo()
    {
        var rig = NewRig();
        var time = DraftClock(rig);
        rig.Mate.WriteInput(B64("abandoned"), fromUser: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);

        var send = CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed" });
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(send.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        var d = Delivery(await send.WaitAsync(Bound), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.True(d.GetProperty("draftExpired").GetBoolean());
        Assert.Equal(60_000, d.GetProperty("waitedForDraftMs").GetInt64());
        Assert.Equal(0, rig.Mate.Draft.Length); // its Enter took the user's line with it
    }

    [Fact]
    public async Task Typed_WhenTheUsersEnterStartedACommand_IsRefusedAsBusy()
    {
        var rig = NewRig();
        DraftClock(rig);
        rig.Mate.WriteInput(B64("make"), fromUser: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var send = CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed" });
        Assert.False(send.IsCompleted);

        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        rig.Mate.Draft.ObserveUser("\r"u8);
        var d = Delivery(await send.WaitAsync(Bound), rig.MatePane);
        Assert.Equal("busy", d.GetProperty("reason").GetString());
        Assert.True(d.TryGetProperty("waitedForDraftMs", out _));
        Assert.Equal("make", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_WithTheDraftWaitOff_GoesInAtOnce()
    {
        var rig = NewRig();
        DraftClock(rig);
        rig.Processes.DraftWait = TimeSpan.Zero;
        rig.Mate.WriteInput(B64("draft"), fromUser: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var d = Delivery(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "hi", mode = "typed" }).WaitAsync(Bound), rig.MatePane);
        Assert.True(d.GetProperty("delivered").GetBoolean());
        Assert.False(d.TryGetProperty("waitedForDraftMs", out _));
    }

    [Fact]
    public async Task ProcessInput_TheWindowsTypingIsTheDraft_AndAnAgentsEnterWaitsForIt()
    {
        var rig = NewRig(windowDeclared: true);
        var time = DraftClock(rig);

        // The user types through the window: never held, and it opens a draft. A terminal reply
        // the window forwards (cursor position) adds nothing to it.
        var typed = await ProcessInputAsync(rig, rig.Window, "git com\u001b[12;40R").WaitAsync(Bound);
        Assert.True(typed.GetProperty("result").GetProperty("written").GetBoolean());
        Assert.Equal(7, rig.Mate.Draft.Length);

        // An agent's text without Enter is not held (it presses nothing)...
        await ProcessInputAsync(rig, rig.Cli, "x", asProcess: "p-lead").WaitAsync(Bound);
        // ...but its Enter waits for the user's line.
        var agent = ProcessInputAsync(rig, rig.Cli, "ls\r", asProcess: "p-lead");
        Assert.False(agent.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(2));
        await ProcessInputAsync(rig, rig.Window, "\u0015").WaitAsync(Bound); // the user clears it
        var reply = (await agent.WaitAsync(Bound)).GetProperty("result");
        Assert.Equal(2000, reply.GetProperty("waitedForDraftMs").GetInt64());
        Assert.EndsWith("\u0015ls\r", rig.MatePty.Typed);
    }

    [Fact]
    public async Task Typed_ARetryOfAnotherConnectionsMessage_GetsItsOwnId()
    {
        var rig = NewRig();
        var original = Result(await CallAsync(rig, rig.Other, "msg.send", new { to = rig.MatePane, text = "a" })).GetProperty("messageId").GetString();
        var mine = Result(await CallAsync(rig, "msg.send", new { to = rig.MatePane, text = "b", retryOf = original }));
        Assert.NotEqual(original, mine.GetProperty("messageId").GetString());
    }

    [Fact]
    public void TypedLine_StripsControlCharactersFromTheSendersNameToo()
    {
        var sender = new ProcessMailboxes.Sender("%1", "p1", "%1", "evil\u001b]0;x\u0007", "c1");
        var line = MessageRpcHandler.TypedLine(
            new ProcessMailboxes.Message("m1", "m1", null, sender, "%2", "p2", "t", "typed", DateTime.UtcNow), "t");
        Assert.DoesNotContain(line, char.IsControl);
    }

    // ---- wait-for channels --------------------------------------------------------------------

    [Fact]
    public async Task WaitFor_ReturnsWhenSignalled_ThroughTheRpc()
    {
        var rig = NewRig();
        var waiting = CallAsync(rig, rig.Other, "msg.waitFor", new { channel = "build-done", waitMs = 60_000 });
        Assert.False(waiting.IsCompleted);
        Assert.True(Result(await CallAsync(rig, "msg.signal", new { channel = "build-done" })).GetProperty("ok").GetBoolean());
        Assert.True(Result(await waiting.WaitAsync(Bound)).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task WaitFor_RefusesAChannelNameItCannotUse()
    {
        var rig = NewRig();
        Assert.Equal("bad-channel", Reason(await CallAsync(rig, "msg.signal", new { channel = "has space" })));
        Assert.Equal("not-locked", Reason(await CallAsync(rig, "msg.unlock", new { channel = "free" })));
    }

    // ---- the daemon's own notes (fleet over-use) ----------------------------------------------

    [Fact]
    public async Task DaemonNote_Typed_GoesIntoAnIdleTerminalTheWindowHolds_AsOneLineFromBeagleTerm()
    {
        var rig = NewRig(mateHeldByWindow: true, windowDeclared: true);
        rig.Mate.ReportActivity(ActivityClassifier.Idle, null, DateTime.UtcNow);
        var d = await rig.Handler.SendFromDaemonAsync("p-mate", "BeagleTerm fleet", "cap it\nto 2 cores\u001b[0m", typed: true, CancellationToken.None);
        Assert.True(d.Delivered);
        Assert.Matches(@"^\[BeagleTerm fleet \| m\d+-[0-9a-f]{6}\] cap it to 2 cores\[0m\r$", rig.MatePty.Typed);
    }

    [Theory]
    [InlineData(ActivityClassifier.Working, "busy")]
    [InlineData(ActivityClassifier.NeedsInput, "queued")] // Enter would answer whatever the prompt has highlighted: kept in the mailbox
    public async Task DaemonNote_Typed_IsNotTypedUnlessTheTerminalIsIdle(string state, string reason)
    {
        var rig = NewRig();
        rig.Mate.ReportActivity(state, null, DateTime.UtcNow);
        var d = await rig.Handler.SendFromDaemonAsync("p-mate", "BeagleTerm fleet", "cap it", typed: true, CancellationToken.None);
        Assert.False(d.Delivered);
        Assert.Equal(reason, d.Reason);
        Assert.Equal(reason == "queued" ? 1 : 0, rig.Handler.Mailboxes.Count(rig.MatePane));
        Assert.Equal("", rig.MatePty.Typed);
    }

    [Fact]
    public async Task DaemonNote_Mailbox_LandsInTheTerminalsMailbox_WholeAndMultiLine()
    {
        var rig = NewRig();
        rig.Mate.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        var d = await rig.Handler.SendFromDaemonAsync("p-mate", "BeagleTerm fleet", "line one\nline two", typed: false, CancellationToken.None);
        Assert.True(d.Delivered);
        var m = Assert.Single(Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane })).GetProperty("messages").EnumerateArray());
        Assert.Equal("line one\nline two", m.GetProperty("text").GetString());
        Assert.Equal("BeagleTerm fleet", m.GetProperty("from").GetProperty("name").GetString());
        Assert.False((await rig.Handler.SendFromDaemonAsync("p-gone", "BeagleTerm fleet", "x", typed: false, CancellationToken.None)).Delivered);
    }
}
