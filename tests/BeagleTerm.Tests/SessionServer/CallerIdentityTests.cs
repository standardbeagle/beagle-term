using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Who is asking (<see cref="CallerIdentity"/>) and what the user's window lets others do
/// (<see cref="OwnershipGuard"/>, <see cref="UserConsent"/>). The rig is the daemon's process and
/// surface handlers over one client table: a declared window that holds a terminal, a terminal's
/// bctl (<c>Agent</c>, carrying its process token) and an outside client (<c>Stranger</c>, none).
/// Process ids are unique per rig because <see cref="ProcessTokens"/> is process-wide.
/// </summary>
public class CallerIdentityTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class QuietPty : IPtyConnection
    {
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _writes = new();
        public QuietPty() => ReaderStream = new Reader(_killed.Task);
        public Stream ReaderStream { get; }
        public Stream WriterStream => _writes;
        public string Typed { get { lock (_writes) return Encoding.UTF8.GetString(_writes.ToArray()); } }
        public bool Killed => _killed.Task.IsCompleted;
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
        public required SurfaceRpcHandler Surfaces { get; init; }
        public required Peer Window { get; init; }
        public required Peer Agent { get; init; }
        public required Peer Stranger { get; init; }
        public required Peer OtherAgent { get; init; }
        public required ManagedProcess Held { get; init; }
        public required QuietPty HeldPty { get; init; }
        public required ManagedProcess Caller { get; init; }
        public required ManagedProcess AgentHeld { get; init; }
        public required QuietPty AgentHeldPty { get; init; }
    }

    private static Peer NewPeer(ConcurrentDictionary<string, ServerClient> clients, CallerDirectory callers)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }) { Callers = callers };
        clients[client.Id] = client;
        return new Peer(client, sink);
    }

    private static ManagedProcess NewProcess(string id, string name, QuietPty pty) =>
        new(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-1", Kind = ProcessKind.Pty, Command = name, Name = name,
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, pty, onExited: null, hasScreen: true);

    private static Rig NewRig(TimeSpan? consentTimeout = null, bool sameSession = false, bool windowShows = true)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var processes = new ProcessRpcHandler(new(), clients);
        var surfaces = new SurfaceRpcHandler(new MessageRpcHandler(processes).Resolve);
        surfaces.Consent.Timeout = consentTimeout ?? Bound;
        processes.ProcessGone = surfaces.OnProcessGone;
        var callers = new CallerDirectory(clients) { Consent = surfaces.Consent, NameOf = processes.NameOf };

        var window = NewPeer(clients, callers);
        Assert.True(window.Client.TryDeclareWindow());
        if (windowShows) Subscribe(surfaces, window);
        var otherAgent = NewPeer(clients, callers);

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var heldPty = new QuietPty();
        var held = NewProcess("p-held-" + suffix, "build", heldPty);
        var caller = NewProcess("p-caller-" + suffix, "claude", new QuietPty());
        var agentHeldPty = new QuietPty();
        var agentHeld = NewProcess("p-agentheld-" + suffix, "codex", agentHeldPty);
        held.AttachAndStartReading(window.Client);
        caller.AttachAndStartReading(null);
        agentHeld.AttachAndStartReading(otherAgent.Client);
        foreach (var p in new[] { held, caller, agentHeld }) processes.SeedProcessForTest(p);
        if (sameSession)
        {
            var lead = processes.Panes.Allocate();
            processes.Panes.Bind(held.Model.Id, lead, lead, title: "build", cwd: "/w");
            var mate = processes.Panes.Allocate();
            processes.Panes.Bind(caller.Model.Id, mate, lead, title: "claude", cwd: "/w");
        }
        return new Rig
        {
            Processes = processes, Surfaces = surfaces, Window = window, OtherAgent = otherAgent,
            Agent = NewPeer(clients, callers), Stranger = NewPeer(clients, callers),
            Held = held, HeldPty = heldPty, Caller = caller, AgentHeld = agentHeld, AgentHeldPty = agentHeldPty,
        };
    }

    /// <summary>The window is shown the surfaces of this server, as it is after its first word on a host.</summary>
    private static void Subscribe(SurfaceRpcHandler surfaces, Peer window)
    {
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "surface.list", new { window = true, subscribe = true }))!;
        surfaces.HandleAsync("surface.list", window.Client, request, CancellationToken.None).GetAwaiter().GetResult();
        lock (window.Sink) window.Sink.SetLength(0);
    }

    /// <summary>Sends from <paramref name="peer"/>; the Agent carries the caller process's token.</summary>
    private static async Task<JsonElement> CallAsync(Rig rig, Peer peer, string method, object args)
    {
        lock (peer.Sink) peer.Sink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        if (peer == rig.Agent) node[ProcessTokens.Param] = ProcessTokens.Issue(rig.Caller.Model.Id);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!;
        if (method.StartsWith("surface.", StringComparison.Ordinal))
            await rig.Surfaces.HandleAsync(method, peer.Client, request, CancellationToken.None);
        else
            await rig.Processes.HandleAsync(method, peer.Client, request, CancellationToken.None);
        string text;
        lock (peer.Sink) text = Encoding.UTF8.GetString(peer.Sink.ToArray());
        // Before its answer the asker is told that it waits for the user, and a window is told of surfaces.
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement)
            .First(frame => frame.TryGetProperty("id", out _)).Clone();
    }

    private static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    private static JsonElement ErrorData(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data") : throw new Xunit.Sdk.XunitException("not refused: " + reply);

    private static string Input(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>The consent question posted on <paramref name="processId"/>, once it appears.</summary>
    private static async Task<SurfaceRecord> QuestionAsync(Rig rig, string processId)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var q = rig.Surfaces.Store.List().FirstOrDefault(r => r.OwnerProcessId == processId && UserConsent.IsConsent(r));
            if (q is not null) return q;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("no consent question was asked");
            await Task.Delay(10);
        }
    }

    private static bool Asked(Rig rig) => rig.Surfaces.Store.List().Any(UserConsent.IsConsent);

    // ---- the token ----------------------------------------------------------------------------

    [Fact]
    public void AToken_MapsToItsProcess_UntilRevoked()
    {
        var pid = "p-token-" + Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(pid);
        Assert.Equal(token, ProcessTokens.Issue(pid));
        Assert.NotEqual(pid, token);
        Assert.True(token.Length >= 40);
        Assert.Equal(pid, ProcessTokens.ProcessOf(token));

        ProcessTokens.Revoke(pid);
        Assert.Null(ProcessTokens.ProcessOf(token));
        Assert.Null(ProcessTokens.ProcessOf(new string('x', ProcessTokens.MaxTokenChars + 1)));
        Assert.Null(ProcessTokens.ProcessOf(""));
    }

    [Fact]
    public void Self_IsTheTokensProcess_AndAClaimNamingAnotherIsRefused()
    {
        var live = new HashSet<string> { "a", "b" };
        string? Resolve(string id) => live.Contains(id) ? id : null;

        Assert.Equal(("a", (CallerIdentity.Refusal?)null), CallerIdentity.Self(new Caller("a", false), null, Resolve, x => x));
        Assert.Equal("a", CallerIdentity.Self(new Caller("a", false), "a", Resolve, x => x).Self);
        Assert.Equal(CallerIdentity.NotYou, CallerIdentity.Self(new Caller("a", false), "b", Resolve, x => x).Refused);
        Assert.Equal(CallerIdentity.NoIdentity, CallerIdentity.Self(new Caller(null, false), "b", Resolve, x => x).Refused);
        Assert.Equal(CallerIdentity.NoIdentity, CallerIdentity.Self(new Caller(null, false), null, Resolve, x => x).Refused);
        Assert.Equal("b", CallerIdentity.Self(new Caller(null, true), "b", Resolve, x => x).Self);
        Assert.Equal(CallerIdentity.NoIdentity, CallerIdentity.Self(new Caller(null, true), "gone", Resolve, x => x).Refused);
    }

    [Fact]
    public void Self_ARemoteWindow_ActsAsTheUser_NeverAsOneOfTheUsersTerminals()
    {
        var live = new HashSet<string> { "a", "b" };
        string? Resolve(string id) => live.Contains(id) ? id : null;
        var phone = new Caller(null, true, WindowOrigin.Remote);
        Assert.True(phone.IsWindow);
        Assert.False(phone.IsLocalWindow);
        Assert.Equal(CallerIdentity.NoIdentity, CallerIdentity.Self(phone, "b", Resolve, x => x).Refused);
        Assert.True(new Caller(null, true).IsLocalWindow);
        Assert.False(new Caller(null, false).IsLocalWindow);
    }

    // ---- declaring a window ---------------------------------------------------------------------

    private static JsonRpcRequest Req(object args) =>
        JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "surface.list", args))!;

    private static ServerClient BareClient() =>
        new(new StreamReader(Stream.Null), new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });

    [Fact]
    public void ADeclaration_IsWindowTrue_RemoteBesideItSaysWhere_AndRemoteAloneDeclaresNothing()
    {
        var local = BareClient();
        Assert.True(local.TryDeclareWindow(Req(new { window = true })));
        Assert.True(local.IsWindow);
        Assert.True(local.IsLocalWindow);
        Assert.Equal(WindowOrigin.Local, local.WindowOrigin);

        var phone = BareClient();
        Assert.True(phone.TryDeclareWindow(Req(new { window = true, remote = true })));
        Assert.True(phone.IsWindow);
        Assert.False(phone.IsLocalWindow);
        Assert.Equal(WindowOrigin.Remote, phone.WindowOrigin);

        var neither = BareClient();
        Assert.False(neither.TryDeclareWindow(Req(new { remote = true })));
        Assert.False(neither.TryDeclareWindow(Req(new { window = "true" })));
        Assert.False(neither.IsWindow);
    }

    [Fact]
    public void Remote_IsSticky_ALaterPlainDeclarationNeverMakesItLocal()
    {
        var phone = BareClient();
        Assert.True(phone.TryDeclareWindow(WindowOrigin.Remote));
        Assert.True(phone.TryDeclareWindow(Req(new { window = true })));
        Assert.False(phone.IsLocalWindow);

        // And a local window that later says remote becomes remote: the safe direction.
        var gui = BareClient();
        Assert.True(gui.TryDeclareWindow());
        Assert.True(gui.TryDeclareWindow(WindowOrigin.Remote));
        Assert.False(gui.IsLocalWindow);
    }

    /// <summary>
    /// A connection that has presented a terminal's token is that terminal's, whatever it declares: a
    /// remote declaration is refused exactly as a local one is, through the real declaring handler too.
    /// </summary>
    [Fact]
    public async Task ARemoteDeclaration_IsRefused_OnceTheConnectionPresentedAProcessToken()
    {
        var bare = BareClient();
        bare.MarkProcessCaller();
        Assert.False(bare.TryDeclareWindow(WindowOrigin.Remote));
        Assert.False(bare.TryDeclareWindow(Req(new { window = true, remote = true })));
        Assert.False(bare.IsWindow);
        Assert.False(bare.IsLocalWindow);

        var rig = NewRig();
        await CallAsync(rig, rig.Agent, "surface.close", new { id = "none" }); // presents the terminal's token
        Assert.True(rig.Agent.Client.IsProcessCaller);
        Result(await CallAsync(rig, rig.Agent, "surface.list", new { window = true, remote = true }));
        Assert.False(rig.Agent.Client.IsWindow);
        Result(await CallAsync(rig, rig.Stranger, "surface.list", new { window = true, remote = true }));
        Assert.True(rig.Stranger.Client.IsWindow);
        Assert.False(rig.Stranger.Client.IsLocalWindow);
    }

    [Fact]
    public void ProcessGone_RevokesItsToken()
    {
        var rig = NewRig();
        var token = ProcessTokens.Issue(rig.Caller.Model.Id);
        rig.Processes.RaiseProcessGoneForTest(rig.Caller.Model.Id);
        Assert.Null(ProcessTokens.ProcessOf(token));
    }

    // ---- the user's window --------------------------------------------------------------------

    [Fact]
    public async Task AWindowHeldTerminal_RefusesATerminal_WithoutNamingTheWindow()
    {
        var rig = NewRig();
        var data = ErrorData(await CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id }));
        Assert.Equal("user", data.GetProperty("heldBy").GetString());
        Assert.False(data.TryGetProperty("holderClientId", out _), "a user-held refusal must not hand out the window's id");
        Assert.False(rig.HeldPty.Killed);
        Assert.False(Asked(rig));
    }

    [Fact]
    public async Task ForcingWithTheWindowsId_IsNoBypass_ItOnlyAsksTheUser()
    {
        var rig = NewRig(consentTimeout: TimeSpan.FromMilliseconds(200));
        var reply = await CallAsync(rig, rig.Stranger, "process.kill",
            new { processId = rig.Held.Model.Id, force = rig.Window.Client.Id });
        Assert.Equal("user-no-answer", ErrorData(reply).GetProperty("reason").GetString());
        Assert.False(rig.HeldPty.Killed);
        Assert.False(Asked(rig), "an unanswered question is taken down");
    }

    [Fact]
    public async Task ForceUser_WaitsForTheUser_AndProceedsOnAllow()
    {
        var rig = NewRig();
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Assert.False(kill.IsCompleted);
        Assert.False(rig.HeldPty.Killed);
        Assert.Contains("Claude Code", q.Data.GetProperty("markdown").GetString());

        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction }));
        Assert.True(Result(await kill.WaitAsync(Bound)).GetProperty("killed").GetBoolean());
        Assert.True(rig.HeldPty.Killed);
    }

    [Fact]
    public async Task APaneMovedWhileTheUserIsAsked_IsClosedInTheWindowItIsInNow()
    {
        var rig = NewRig();
        var (held, _, elsewhere) = BindPanes(rig);
        var kill = CallAsync(rig, rig.Agent, "pane.kill", new { target = held, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Assert.True(rig.Processes.Panes.Move(rig.Held.Model.Id, elsewhere));
        await AllowAsync(rig, q);

        Result(await kill.WaitAsync(Bound));
        Assert.Contains("process.paneClosed", Heard(rig.OtherAgent));
    }

    [Fact]
    public async Task ATargetMovedWhileTheUserIsAsked_IsJoinedWhereItIsNow()
    {
        var rig = NewRig();
        var (held, target, elsewhere) = BindPanes(rig);
        var join = CallAsync(rig, rig.Agent, "pane.join", new { source = held, target, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Assert.True(rig.Processes.Panes.Move(rig.Caller.Model.Id, elsewhere));
        await AllowAsync(rig, q);

        Assert.Equal(PaneRegistry.WindowId(elsewhere), Result(await join.WaitAsync(Bound)).GetProperty("windowId").GetString());
        Assert.True(rig.Processes.Panes.TryGet(rig.Held.Model.Id, out var pane));
        Assert.Equal(elsewhere, pane.Window);
    }

    /// <summary>The user's terminal, the asking one and one held by another client, each in a window of its own.</summary>
    private static (string Held, string Asking, int Elsewhere) BindPanes(Rig rig)
    {
        int Bind(ManagedProcess p)
        {
            var number = rig.Processes.Panes.Allocate();
            rig.Processes.Panes.Bind(p.Model.Id, number, number, cwd: "/w");
            return number;
        }
        rig.Processes.SeedOwnerForTest(rig.AgentHeld.Model.Id, rig.OtherAgent.Client.Id);
        return (PaneRegistry.PaneId(Bind(rig.Held)), PaneRegistry.PaneId(Bind(rig.Caller)), Bind(rig.AgentHeld));
    }

    private static async Task AllowAsync(Rig rig, SurfaceRecord q) =>
        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction }));

    private static string Heard(Peer peer)
    {
        lock (peer.Sink) return Encoding.UTF8.GetString(peer.Sink.ToArray());
    }

    [Fact]
    public async Task ForceUser_IsRefused_WhenTheUserDenies()
    {
        var rig = NewRig();
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.DenyAction }));

        Assert.Equal("user-declined", ErrorData(await kill.WaitAsync(Bound)).GetProperty("reason").GetString());
        Assert.False(rig.HeldPty.Killed);
        Assert.False(Asked(rig));
    }

    [Fact]
    public async Task ForceUser_IsRefused_WhenTheUserDismissesTheQuestion()
    {
        var rig = NewRig();
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, rig.Window, "surface.close", new { ownerProcessId = q.OwnerProcessId, id = q.Id, by = "user" }));

        Assert.Equal("user-declined", ErrorData(await kill.WaitAsync(Bound)).GetProperty("reason").GetString());
        Assert.False(rig.HeldPty.Killed);
    }

    [Fact]
    public async Task ForceUser_IsRefused_WhenNobodyAnswers()
    {
        var rig = NewRig(consentTimeout: TimeSpan.FromMilliseconds(200));
        var reply = await CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        Assert.Equal("user-no-answer", ErrorData(reply).GetProperty("reason").GetString());
        Assert.False(rig.HeldPty.Killed);
        Assert.False(Asked(rig));
    }

    [Fact]
    public async Task ForceUser_IsRefusedAtOnce_WhenNoWindowIsThereToAsk()
    {
        var rig = NewRig(windowShows: false);
        var reply = await CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        Assert.Equal("user-no-window", ErrorData(reply).GetProperty("reason").GetString());
        Assert.Contains("no BeagleTerm window is open", reply.GetProperty("error").GetProperty("message").GetString());
        Assert.False(rig.HeldPty.Killed);
        Assert.Empty(rig.Surfaces.Consent.Recent);

        // The window a live upgrade cut off is on its way back: the user is asked.
        rig.Surfaces.Store.ExpectWindow();
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Assert.True(rig.Surfaces.Consent.TryAnswer(q.OwnerProcessId, q.Id, allow: false));
        Assert.Equal("user-declined", ErrorData(await kill).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task TheAskerIsToldThatItWaits_AndNobodyElseIs()
    {
        var rig = NewRig();
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        await QuestionAsync(rig, rig.Held.Model.Id);
        string Heard(Peer peer) { lock (peer.Sink) return Encoding.UTF8.GetString(peer.Sink.ToArray()); }
        Assert.True(await Eventually(() => Heard(rig.Agent).Contains($"\"method\":\"{UserConsent.WaitingMethod}\"")), "the asker was not told");
        Assert.DoesNotContain(UserConsent.WaitingMethod, Heard(rig.Stranger));
        Assert.DoesNotContain(UserConsent.WaitingMethod, Heard(rig.Window));
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.DenyAction }));
        Assert.Equal("user-declined", ErrorData(await kill).GetProperty("reason").GetString());
    }

    private static async Task<bool> Eventually(Func<bool> holds)
    {
        for (var deadline = DateTime.UtcNow + Bound; DateTime.UtcNow < deadline; await Task.Delay(10))
            if (holds()) return true;
        return holds();
    }

    [Fact]
    public async Task ADaemonQuestion_IsAnsweredByWhatRegisteredIt_AndItsPrefixIsReserved()
    {
        var rig = NewRig();
        var answers = new List<(string Owner, string Id, string? Action)>();
        var registration = rig.Surfaces.RegisterDaemonQuestions("beagle-test-q-", (owner, id, action) =>
        {
            answers.Add((owner, id, action));
            return true;
        });
        Post("beagle-test-q-1");

        Assert.Equal("bad-id", ErrorData(await CallAsync(rig, rig.Agent, "surface.post", new
        {
            id = "beagle-test-q-2", kind = "markdown", data = new { markdown = "forged" },
        })).GetProperty("reason").GetString());
        Assert.Equal("window-only", ErrorData(await CallAsync(rig, rig.Agent, "surface.action",
            new { ownerProcessId = rig.Held.Model.Id, id = "beagle-test-q-1", actionId = "go" })).GetProperty("reason").GetString());

        Result(await CallAsync(rig, rig.Window, "surface.action", new { ownerProcessId = rig.Held.Model.Id, id = "beagle-test-q-1", actionId = "go" }));
        Result(await CallAsync(rig, rig.Window, "surface.close", new { ownerProcessId = rig.Held.Model.Id, id = "beagle-test-q-1", by = "user" }));
        Assert.Equal([(rig.Held.Model.Id, "beagle-test-q-1", (string?)"go"), (rig.Held.Model.Id, "beagle-test-q-1", null)], answers);

        // Unregistered: nothing answers it, and consent does not take an action it never offered.
        registration.Dispose();
        ErrorData(await CallAsync(rig, rig.Window, "surface.action", new { ownerProcessId = rig.Held.Model.Id, id = "beagle-test-q-1", actionId = "go" }));
        Assert.Equal(2, answers.Count);

        void Post(string id)
        {
            var go = new SurfaceAction("go", "Go", null, new SurfaceEffect("event", null, null), null);
            var record = new SurfaceRecord(id, rig.Held.Model.Id, new SurfaceEmitter(UserConsent.Carrier, "test", null),
                UserConsent.Carrier, "markdown", "Q", "panel", JsonSerializer.SerializeToElement(new { markdown = "?" }),
                [go], "fresh", rig.Surfaces.Store.NextSeq(), DateTime.UtcNow, 600);
            Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Store.Put(record, byUser: true));
        }
    }

    [Fact]
    public async Task TheQuestion_CannotBeAnsweredClosedOrForged_ByAnyoneButTheWindow()
    {
        var rig = NewRig();
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);

        foreach (var peer in new[] { rig.Agent, rig.Stranger })
        {
            Assert.Equal("window-only", ErrorData(await CallAsync(rig, peer, "surface.action",
                new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction })).GetProperty("reason").GetString());
            ErrorData(await CallAsync(rig, peer, "surface.close", new { ownerProcessId = q.OwnerProcessId, id = q.Id }));
        }
        Assert.Equal("bad-id", ErrorData(await CallAsync(rig, rig.Agent, "surface.post", new
        {
            id = UserConsent.IdPrefix + "999", kind = "markdown", data = new { markdown = "Allow?" },
        })).GetProperty("reason").GetString());
        Assert.False(kill.IsCompleted);
        Assert.False(rig.HeldPty.Killed);

        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.DenyAction }));
        ErrorData(await kill.WaitAsync(Bound));
    }

    [Fact]
    public async Task AnAllow_IsRemembered_ForThatCallerAndTerminal()
    {
        var rig = NewRig();
        var first = CallAsync(rig, rig.Agent, "process.input",
            new { processId = rig.Held.Model.Id, data = Input("one"), force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction }));
        Result(await first.WaitAsync(Bound));

        Result(await CallAsync(rig, rig.Agent, "process.input",
            new { processId = rig.Held.Model.Id, data = Input("two"), force = "user" }).WaitAsync(Bound));
        Assert.Equal("onetwo", rig.HeldPty.Typed);
        Assert.False(Asked(rig));
    }

    [Fact]
    public async Task AWindowHeldTerminal_TakesInputFromAPaneOfItsOwnSession_WithoutAsking()
    {
        var rig = NewRig(sameSession: true);
        Result(await CallAsync(rig, rig.Agent, "process.input", new { processId = rig.Held.Model.Id, data = Input("hi") }));
        Assert.Equal("hi", rig.HeldPty.Typed);

        // The relation is proved by the token, never by a claim: the same request with none is refused.
        ErrorData(await CallAsync(rig, rig.Stranger, "process.input", new { processId = rig.Held.Model.Id, data = Input("x") }));
        Assert.Equal("hi", rig.HeldPty.Typed);
    }

    [Fact]
    public async Task TheWindow_ActsOnWhatItHolds_AsBefore()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Window, "process.input", new { processId = rig.Held.Model.Id, data = Input("ls") }));
        Assert.Equal("ls", rig.HeldPty.Typed);
    }

    // ---- another agent's client keeps force-by-id ---------------------------------------------

    [Fact]
    public async Task AnAgentHeldTerminal_NamesItsHolder_AndForcingWithThatIdOverrides()
    {
        var rig = NewRig();
        var data = ErrorData(await CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.AgentHeld.Model.Id }));
        Assert.Equal(rig.OtherAgent.Client.Id, data.GetProperty("holderClientId").GetString());
        Assert.False(rig.AgentHeldPty.Killed);

        Result(await CallAsync(rig, rig.Agent, "process.kill",
            new { processId = rig.AgentHeld.Model.Id, force = rig.OtherAgent.Client.Id }));
        Assert.True(rig.AgentHeldPty.Killed);
        Assert.False(Asked(rig));
    }

    // ---- attach cannot take a window's terminal away ------------------------------------------

    [Fact]
    public async Task ATakeoverAttach_OfAWindowHeldTerminal_IsRefused_ToATerminal()
    {
        var rig = NewRig();
        var data = ErrorData(await CallAsync(rig, rig.Agent, "process.attach",
            new { processId = rig.Held.Model.Id, takeover = rig.Window.Client.Id }));
        Assert.Equal("user", data.GetProperty("heldBy").GetString());
        Assert.Equal(rig.Window.Client.Id, rig.Held.AttachedClientId);
    }

    // ---- a consent card answered from the phone (approve scope, WebAuthn) --------------------------------------------

    private static Peer RemoteWindow(Rig rig)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var peer = NewPeer(clients, rig.Window.Client.Callers!);
        Assert.True(peer.Client.TryDeclareWindow(WindowOrigin.Remote));
        return peer;
    }

    [Fact]
    public async Task AConsentCard_FromARemoteWindow_NeedsTheVerifiedDevice_AndIsRecordedWithIt()
    {
        var rig = NewRig();
        var phone = RemoteWindow(rig);
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);

        // The web host relays only after verifying an assertion, and says whose. Without that word: refused.
        Assert.Equal("verification-required", ErrorData(await CallAsync(rig, phone, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction })).GetProperty("reason").GetString());
        Assert.Equal("verification-required", ErrorData(await CallAsync(rig, phone, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction,
                  approvedBy = new { deviceId = "d_0123456789abcdefghjkmnpqrs", method = "tap" } })).GetProperty("reason").GetString());
        Assert.False(kill.IsCompleted);

        Result(await CallAsync(rig, phone, "surface.action", new
        {
            ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction,
            approvedBy = new { deviceId = "d_0123456789abcdefghjkmnpqrs", method = "webauthn" },
        }));
        Assert.True(Result(await kill.WaitAsync(Bound)).GetProperty("killed").GetBoolean());
        var answer = rig.Surfaces.Consent.Recent[^1];
        Assert.Equal(q.Id, answer.Id);
        Assert.Equal(UserConsent.Outcome.Allowed, answer.Outcome);
        Assert.Equal("device d_0123456789abcdefghjkmnpqrs (webauthn)", answer.By);
    }

    [Fact]
    public async Task AVerifiedDeny_FromARemoteWindow_Declines_AndTheLocalWindowIsRecordedAsItself()
    {
        var rig = NewRig();
        var phone = RemoteWindow(rig);
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, phone, "surface.action", new
        {
            ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.DenyAction,
            approvedBy = new { deviceId = "d_0123456789abcdefghjkmnpqrs", method = "webauthn" },
        }));
        Assert.Equal("user-declined", ErrorData(await kill.WaitAsync(Bound)).GetProperty("reason").GetString());
        Assert.Equal(UserConsent.Outcome.Declined, rig.Surfaces.Consent.Recent[^1].Outcome);
        Assert.StartsWith("device d_", rig.Surfaces.Consent.Recent[^1].By);

        var again = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q2 = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q2.OwnerProcessId, id = q2.Id, actionId = UserConsent.DenyAction }));
        await again.WaitAsync(Bound);
        Assert.Equal("window", rig.Surfaces.Consent.Recent[^1].By);
    }

    [Fact]
    public async Task AConsentAnsweredOnTheDesktop_IsSettled_AndTheVerifiedPhoneIsToldWhere_NotNoSuchAction()
    {
        var rig = NewRig();
        var phone = RemoteWindow(rig);
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction }));
        Assert.True(Result(await kill.WaitAsync(Bound)).GetProperty("killed").GetBoolean());

        // The phone's verified answer arrives second: first answer wins, and the refusal says where it was given.
        var late = await CallAsync(rig, phone, "surface.action", new
        {
            ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.DenyAction,
            approvedBy = new { deviceId = "d_0123456789abcdefghjkmnpqrs", method = "webauthn" },
        });
        Assert.Equal("answered", ErrorData(late).GetProperty("reason").GetString());
        Assert.Equal("desktop", ErrorData(late).GetProperty("on").GetString());
        Assert.Equal("Already answered on the desktop", late.GetProperty("error").GetProperty("message").GetString());
        // And a second desktop window's double tap is told the same, never "no such surface".
        Assert.Equal("answered", ErrorData(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction })).GetProperty("reason").GetString());
        Assert.Equal(UserConsent.Outcome.Allowed, Assert.Single(rig.Surfaces.Consent.Recent, a => a.Id == q.Id).Outcome);
    }

    [Fact]
    public async Task AConsentAnsweredOnThePhone_TellsTheDesktopItWasAnsweredOnTheWebClient()
    {
        var rig = NewRig();
        var phone = RemoteWindow(rig);
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Result(await CallAsync(rig, phone, "surface.action", new
        {
            ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.DenyAction,
            approvedBy = new { deviceId = "d_0123456789abcdefghjkmnpqrs", method = "webauthn" },
        }));
        await kill.WaitAsync(Bound);
        var late = await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction });
        Assert.Equal("web", ErrorData(late).GetProperty("on").GetString());
        Assert.Equal("Already answered on the web client", late.GetProperty("error").GetProperty("message").GetString());
        Assert.False(rig.HeldPty.Killed);
        Assert.Equal(ClientKinds.Web, rig.Surfaces.Consent.Recent[^1].On);
    }

    [Fact]
    public async Task AConsentNobodyAnswered_IsExpired_ForALateAnswer()
    {
        var rig = NewRig(consentTimeout: TimeSpan.FromMilliseconds(200));
        var kill = CallAsync(rig, rig.Agent, "process.kill", new { processId = rig.Held.Model.Id, force = "user" });
        var q = await QuestionAsync(rig, rig.Held.Model.Id);
        Assert.Equal("user-no-answer", ErrorData(await kill.WaitAsync(Bound)).GetProperty("reason").GetString());
        Assert.Equal("expired", ErrorData(await CallAsync(rig, rig.Window, "surface.action",
            new { ownerProcessId = q.OwnerProcessId, id = q.Id, actionId = UserConsent.AllowAction })).GetProperty("reason").GetString());
        Assert.False(rig.HeldPty.Killed);
    }

    [Fact]
    public async Task ARemoteWindow_NeverAnswersAnotherSessionServerQuestion_EvenVerified()
    {
        var rig = NewRig();
        var phone = RemoteWindow(rig);
        var answered = 0;
        using var _ = rig.Surfaces.RegisterDaemonQuestions("beagle-test-", (_, _, _) => Interlocked.Increment(ref answered) > 0);
        var id = "beagle-test-1";
        var record = new SurfaceRecord(id, rig.Held.Model.Id, new SurfaceEmitter(UserConsent.Carrier, "test", null),
            UserConsent.Carrier, "markdown", "Q", "panel", JsonSerializer.SerializeToElement(new { markdown = "?" }),
            [new SurfaceAction("allow", "Allow", null, new SurfaceEffect("event", null, null), null)], "fresh",
            rig.Surfaces.Store.NextSeq(), DateTime.UtcNow, 300);
        Assert.Equal(SurfaceStore.PutResult.Ok, rig.Surfaces.Store.Put(record, byUser: true));

        Assert.Equal("verification-required", ErrorData(await CallAsync(rig, phone, "surface.action", new
        {
            ownerProcessId = rig.Held.Model.Id, id, actionId = "allow",
            approvedBy = new { deviceId = "d_0123456789abcdefghjkmnpqrs", method = "webauthn" },
        })).GetProperty("reason").GetString());
        Assert.Equal(0, answered);
    }
}
