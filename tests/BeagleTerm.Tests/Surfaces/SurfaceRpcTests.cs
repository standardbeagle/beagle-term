using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>
/// <c>surface.*</c> — a program posting surfaces, a GUI watching them, and the user's answer going
/// back. The rig is one terminal process (the emitter), a GUI connection (<c>Gui</c>) and a bctl
/// connection (<c>Cli</c>) that posts on the emitter's behalf, the way <c>bctl mcp</c> does.
/// </summary>
public partial class SurfaceRpcTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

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

    internal sealed record Peer(ServerClient Client, MemoryStream Sink);

    internal sealed class Rig
    {
        public required ProcessRpcHandler Processes { get; init; }
        public required SurfaceRpcHandler Handler { get; init; }
        public required Peer Gui { get; init; }
        public required Peer Cli { get; init; }
        public required Peer Stranger { get; init; }
        public required ManagedProcess Agent { get; init; }
    }

    private static Peer NewPeer(ConcurrentDictionary<string, ServerClient> clients)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        clients[client.Id] = client;
        return new Peer(client, sink);
    }

    internal static Rig NewRig(SurfaceStore? store = null, BeagleTerm.SessionServer.Posts.PostStore? posts = null)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var processes = new ProcessRpcHandler(new(), clients);
        var agent = new ManagedProcess(new ProcessModel
        {
            Id = "p-agent", SessionManagerId = "sm-7", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new QuietPty(), onExited: null, hasScreen: true);
        agent.AttachAndStartReading(null);
        processes.SeedProcessForTest(agent);
        var messages = new MessageRpcHandler(processes);
        var handler = new SurfaceRpcHandler(messages.Resolve, store, posts);
        processes.ProcessGone = handler.OnProcessGone;
        var gui = NewPeer(clients);
        Assert.True(gui.Client.TryDeclareWindow());
        return new Rig { Processes = processes, Handler = handler, Gui = gui, Cli = NewPeer(clients), Stranger = NewPeer(clients), Agent = agent };
    }

    /// <summary>
    /// Sends <paramref name="args"/> from <paramref name="peer"/>. The Cli carries the agent's process
    /// token, as bctl in the agent's terminal does; the Gui (a declared window) and the Stranger
    /// (an old or outside client) carry none.
    /// </summary>
    internal static async Task<JsonElement> CallAsync(Rig rig, Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        if (peer == rig.Cli) node[ProcessTokens.Param] = ProcessTokens.Issue(rig.Agent.Model.Id);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, node))!;
        await rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        // A window that shows this daemon's surfaces hears of the change too, before its reply.
        return Encoding.UTF8.GetString(peer.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).First(m => m.TryGetProperty("id", out _));
    }

    internal static JsonElement Result(JsonElement reply) =>
        reply.TryGetProperty("result", out var r) ? r : throw new Xunit.Sdk.XunitException("error reply: " + reply);

    internal static string Reason(JsonElement reply) =>
        reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString()!;

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToArray();

    internal static async Task<JsonElement> NotificationAsync(Peer p, string method)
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

    private static object Approval(string id = "plan") => new
    {
        @as = "p-agent", carrier = "mcp", id, kind = "markdown", title = "Plan: ship surfaces", placement = "panel",
        data = new { markdown = "# Plan\n\n1. Daemon store\n2. GUI" },
        actions = new object[]
        {
            new { id = "approve", label = "Approve", key = "a", style = "primary" },
            new { id = "reject", label = "Request changes", key = "r" },
            new { id = "docs", label = "Open docs", effect = new { type = "open", target = "https://example.invalid/docs" } },
        },
    };

    // ---- post ---------------------------------------------------------------------------------

    [Fact]
    public async Task Post_StoresTheSurface_WithTheEmitterTheDaemonResolved()
    {
        var rig = NewRig();
        var s = Result(await CallAsync(rig, rig.Cli, "surface.post", Approval())).GetProperty("surface");

        Assert.Equal("plan", s.GetProperty("id").GetString());
        Assert.Equal("p-agent", s.GetProperty("ownerProcessId").GetString());
        // The emitter is named as every surface names it (docs/design/terminal-names.md).
        Assert.Equal("Claude Code", s.GetProperty("emitter").GetProperty("name").GetString());
        Assert.Equal("mcp", s.GetProperty("carrier").GetString());
        Assert.Equal(3, s.GetProperty("actions").GetArrayLength());
        Assert.Equal("open", s.GetProperty("actions")[2].GetProperty("effect").GetProperty("type").GetString());
    }

    /// <summary>It leaves between its proof and the store: handed to another daemon it is the owner still, ended it is not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Post_AsItsTerminalLeaves_IsKeptOnlyForOneHandedOver(bool handedOver)
    {
        var rig = NewRig();
        rig.Handler.LocateTerminal = who =>
        {
            rig.Processes.ForgetHandedOver(rig.Agent);
            if (!handedOver) rig.Processes.RaiseProcessGoneForTest(rig.Agent.Model.Id);
            return new(new BeagleTerm.SessionServer.Posts.PostTerminal(who, "build"));
        };

        var reply = await CallAsync(rig, rig.Cli, "surface.post",
            new { id = "plan", kind = "markdown", data = new { markdown = "x" }, terminal = "p-build" });

        if (handedOver) Result(reply);
        else Assert.Equal("owner-gone", Reason(reply));
        Assert.Equal(handedOver ? 1 : 0, rig.Handler.Store.List().Count);
    }

    [Fact]
    public async Task Post_WithAKnownId_ReplacesInPlace()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var first = rig.Handler.Store.Get("p-agent", "plan")!.Seq;
        await CallAsync(rig, rig.Cli, "surface.post", Approval());

        Assert.Single(rig.Handler.Store.List());
        Assert.True(rig.Handler.Store.Get("p-agent", "plan")!.Seq > first);
    }

    [Theory]
    [InlineData("nope", "bad-kind")]
    [InlineData("frame", "bad-data")]   // a frame needs data.html
    public async Task Post_RefusesAKindOrDataItCannotRender(string kind, string reason)
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", id = "x", kind, data = new { markdown = "hi" },
        });
        Assert.Equal(reason, Reason(reply));
    }

    [Fact]
    public async Task Post_AsAnotherProcess_IsRefused_EvenWithAValidTokenOfItsOwn()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-nobody", id = "x", kind = "markdown", data = new { markdown = "hi" },
        });
        Assert.Equal("not-you", Reason(reply));
    }

    // ---- caller identity ----------------------------------------------------------------------

    [Fact]
    public async Task Post_WithNoAs_ActsAsTheProcessTheTokenProves()
    {
        var rig = NewRig();
        var s = Result(await CallAsync(rig, rig.Cli, "surface.post", new
        {
            id = "x", kind = "markdown", data = new { markdown = "hi" },
        })).GetProperty("surface");
        Assert.Equal("p-agent", s.GetProperty("ownerProcessId").GetString());
    }

    [Fact]
    public async Task AClaimedAs_WithoutAToken_IsRefused_AndStoresNothing()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Stranger, "surface.post", Approval());
        Assert.Equal("no-identity", Reason(reply));
        Assert.Empty(rig.Handler.Store.List());
        Assert.Equal("no-identity", Reason(await CallAsync(rig, rig.Stranger, "surface.waitEvent", new { @as = "p-agent" })));
    }

    [Fact]
    public async Task AForgedToken_ActsAsNobody()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Stranger, "surface.post", new
        {
            @as = "p-agent", callerToken = "not-a-real-token", id = "x", kind = "markdown", data = new { markdown = "hi" },
        });
        Assert.Equal("no-identity", Reason(reply));
    }

    [Fact]
    public async Task TheUsersWindow_MayActForAnyLiveTerminal()
    {
        var rig = NewRig();
        var s = Result(await CallAsync(rig, rig.Gui, "surface.post", Approval())).GetProperty("surface");
        Assert.Equal("p-agent", s.GetProperty("ownerProcessId").GetString());
    }

    [Fact]
    public async Task AConnectionThatPresentedAToken_CanNeverBecomeAWindow()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Cli, "surface.list", new { window = true }));
        Assert.False(rig.Cli.Client.IsWindow);
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Cli, "surface.action",
            new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" })));
    }

    [Fact]
    public async Task DismissByUser_FromATerminal_IsRefused()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Cli, "surface.close",
            new { ownerProcessId = "p-agent", id = "plan", by = "user" })));
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Stranger, "surface.close",
            new { ownerProcessId = "p-agent", id = "plan", by = "user" })));
        Assert.NotNull(rig.Handler.Store.Get("p-agent", "plan"));
    }

    [Fact]
    public async Task AnAction_FromAnyoneButTheWindow_IsRefused_AndNeverReachesTheEmitter()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.Equal("window-only", Reason(await CallAsync(rig, rig.Stranger, "surface.action",
            new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" })));
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));
    }

    // ---- a gone owner's surfaces --------------------------------------------------------------

    private static async Task<Rig> RigWithAGoneOwnersPinAsync()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", id = "progress", kind = "markdown", placement = "pinned", data = new { markdown = "3/5" },
        });
        rig.Processes.ProcessGone!("p-agent");
        Assert.Equal("closed", rig.Handler.Store.Get("p-agent", "progress")!.State);
        return rig;
    }

    [Fact]
    public async Task AGoneOwnersPin_CanBeClosedByAnyone()
    {
        var rig = await RigWithAGoneOwnersPinAsync();
        Result(await CallAsync(rig, rig.Stranger, "surface.close", new { ownerProcessId = "p-agent", id = "progress" }));
        Assert.Null(rig.Handler.Store.Get("p-agent", "progress"));
    }

    [Fact]
    public async Task AGoneOwnersPin_CanBeDismissedByTheUser()
    {
        var rig = await RigWithAGoneOwnersPinAsync();
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "progress", by = "user" }));
        Assert.Null(rig.Handler.Store.Get("p-agent", "progress"));
    }

    [Fact]
    public async Task ALiveOwnersSurface_CannotBeClosedByAStranger()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var reply = await CallAsync(rig, rig.Stranger, "surface.close", new { ownerProcessId = "p-agent", id = "plan" });
        Assert.Equal("no-identity", Reason(reply));
        Assert.NotNull(rig.Handler.Store.Get("p-agent", "plan"));
    }

    [Fact]
    public async Task Post_CannotClaimTheEscapeSequenceCarrier()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", carrier = "osc", id = "x", kind = "markdown", data = new { markdown = "hi" },
        });
        Assert.Equal("bad-carrier", Reason(reply));
    }

    [Fact]
    public async Task Post_ACommandEffectWithANewline_IsRefused()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", id = "x", kind = "markdown", data = new { markdown = "hi" },
            actions = new[] { new { id = "run", label = "Run", effect = new { type = "command", command = "ls\nrm -rf ~" } } },
        });
        Assert.Equal("bad-actions", Reason(reply));
    }

    /// <summary>
    /// The cap is in bytes and was counted in chars: raw UTF-8 text (what Go's encoder sends) of
    /// three-byte characters was stored at up to three times the budget.
    /// </summary>
    [Fact]
    public async Task Post_UnderTheCapInChars_ButOverItInBytes_IsRefused()
    {
        var rig = NewRig();
        var md = new string('\u20ac', SurfaceStore.MaxPayloadBytes / 3 + 100);
        var token = ProcessTokens.Issue(rig.Agent.Model.Id);
        var line = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"surface.post\",\"params\":{\"as\":\"p-agent\",\"id\":\"wide\","
            + "\"kind\":\"markdown\",\"data\":{\"markdown\":\"" + md + "\"},\"" + ProcessTokens.Param + "\":\"" + token + "\"}}";
        var request = JsonRpcProtocol.TryParseRequest(line)!;
        rig.Cli.Sink.SetLength(0);
        await rig.Handler.HandleAsync("surface.post", rig.Cli.Client, request, CancellationToken.None).WaitAsync(Bound);
        var reply = JsonDocument.Parse(Encoding.UTF8.GetString(rig.Cli.Sink.ToArray()).Split('\n')[0]).RootElement;

        Assert.Equal("too-large", Reason(reply));
    }

    [Fact]
    public async Task Post_OverThePayloadCap_IsRefusedBeforeItIsStored()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", id = "big", kind = "markdown",
            data = new { markdown = new string('x', SurfaceStore.MaxPayloadBytes + 1) },
        });
        Assert.Equal("too-large", Reason(reply));
        Assert.Equal(0, rig.Handler.Store.TotalBytes);
    }

    [Fact]
    public async Task Update_ChangesOnlyWhatItNames()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var s = Result(await CallAsync(rig, rig.Cli, "surface.update", new { @as = "p-agent", id = "plan", state = "stale" }))
            .GetProperty("surface");

        Assert.Equal("stale", s.GetProperty("state").GetString());
        Assert.Equal("Plan: ship surfaces", s.GetProperty("title").GetString());
        Assert.Equal(3, s.GetProperty("actions").GetArrayLength());
    }

    // ---- the GUI ------------------------------------------------------------------------------

    [Fact]
    public async Task ASubscribedGui_HearsChangesAndRemovals()
    {
        var rig = NewRig();
        Result(await CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true }));
        rig.Gui.Sink.SetLength(0);

        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var changed = await NotificationAsync(rig.Gui, "surface.changed");
        Assert.Equal("plan", changed.GetProperty("surface").GetProperty("id").GetString());

        await CallAsync(rig, rig.Cli, "surface.close", new { @as = "p-agent", id = "plan" });
        var removed = await NotificationAsync(rig.Gui, "surface.removed");
        Assert.Equal("closed", removed.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ADisconnectedGui_HearsNothingMore()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true });
        rig.Handler.CleanupClient(rig.Gui.Client.Id);
        rig.Gui.Sink.SetLength(0);

        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await Task.Delay(50);
        Assert.Empty(Frames(rig.Gui));
    }

    // ---- the answer going back ----------------------------------------------------------------

    [Fact]
    public async Task WaitEvent_IsReleasedByTheUsersAction_WithTheFormValues()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());

        var waiting = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 10_000 });
        var answered = Result(await CallAsync(rig, rig.Gui, "surface.action", new
        {
            ownerProcessId = "p-agent", id = "plan", actionId = "reject", values = new { comment = "split commit 2" },
        }));
        Assert.True(answered.GetProperty("delivered").GetBoolean());

        var e = Assert.Single(Result(await waiting.WaitAsync(Bound)).GetProperty("events").EnumerateArray());
        Assert.Equal("action", e.GetProperty("type").GetString());
        Assert.Equal("reject", e.GetProperty("actionId").GetString());
        Assert.Equal("split commit 2", e.GetProperty("values").GetProperty("comment").GetString());
    }

    [Fact]
    public async Task WaitEvent_OnAShownSurface_SaysTheTerminalNeedsInput_UntilTheUserAnswers()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Agent.CurrentActivity(DateTime.UtcNow)?.State);

        var waiting = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 10_000 });
        var deadline = DateTime.UtcNow + Bound;
        while (rig.Agent.CurrentActivity(DateTime.UtcNow)?.State != ActivityClassifier.NeedsInput)
        {
            Assert.True(DateTime.UtcNow < deadline, "the wait never showed as needs-input");
            await Task.Delay(10);
        }
        Assert.Equal("Waiting for your answer: Plan: ship surfaces", rig.Agent.CurrentActivity(DateTime.UtcNow)!.Evidence);

        await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" });
        await waiting.WaitAsync(Bound);
        // Answered: no grace, the program has what it waited for.
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Agent.CurrentActivity(DateTime.UtcNow)?.State);
    }

    [Fact]
    public async Task AnAnswer_EndsTheUserWait_EvenForALongPollThatOutlivesIt()
    {
        // Two long-polls on one surface (a retry beside a wait still in flight): the answer wakes one, the other
        // keeps polling. The question is answered when the answer is recorded, not when every poll returns.
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var first = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 10_000 });
        var second = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 10_000 });
        var deadline = DateTime.UtcNow + Bound;
        while (rig.Agent.CurrentActivity(DateTime.UtcNow)?.State != ActivityClassifier.NeedsInput)
        {
            Assert.True(DateTime.UtcNow < deadline, "the wait never showed as needs-input");
            await Task.Delay(10);
        }

        await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "approve" });
        var woke = await Task.WhenAny(first, second).WaitAsync(Bound);
        var lingering = woke == first ? second : first;
        Assert.False(lingering.IsCompleted, "both polls returned: nothing lingers to test");
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Agent.CurrentActivity(DateTime.UtcNow)?.State);
    }

    [Fact]
    public async Task WaitEvent_ThatRunsOut_KeepsNeedsInputThroughTheNextPoll_ThenLetsGo()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 20 }));
        var ended = DateTime.UtcNow;
        Assert.Equal(ActivityClassifier.NeedsInput, rig.Agent.CurrentActivity(ended)?.State);
        Assert.NotEqual(ActivityClassifier.NeedsInput,
            rig.Agent.CurrentActivity(ended + ManagedProcess.UserWaitGrace + TimeSpan.FromSeconds(1))?.State);
    }

    [Fact]
    public async Task Draining_OrWaitingOnNoSurface_IsNotWaitingOnTheUser()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan" }));
        Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "nothing-up", waitMs = 20 }));
        Assert.NotEqual(ActivityClassifier.NeedsInput, rig.Agent.CurrentActivity(DateTime.UtcNow)?.State);
    }

    [Fact]
    public async Task Action_ThatIsNotAnEvent_NeverReachesTheEmitter()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var reply = await CallAsync(rig, rig.Gui, "surface.action", new { ownerProcessId = "p-agent", id = "plan", actionId = "docs" });
        Assert.Equal("not-an-event", Reason(reply));
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));
    }

    [Fact]
    public async Task Action_ItDidNotDeclare_IsRefused_ExceptFromAFrame()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Assert.Equal("no-action", Reason(await CallAsync(rig, rig.Gui, "surface.action",
            new { ownerProcessId = "p-agent", id = "plan", actionId = "launch-missiles" })));

        await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", carrier = "mcp", id = "dash", kind = "frame", data = new { html = "<p>hi</p>" },
        });
        Result(await CallAsync(rig, rig.Gui, "surface.action",
            new { ownerProcessId = "p-agent", id = "dash", actionId = "row-clicked", values = new { row = 3 } }));
    }

    [Fact]
    public async Task DismissByTheUser_RemovesIt_AndTellsTheEmitter()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        Result(await CallAsync(rig, rig.Gui, "surface.close", new { ownerProcessId = "p-agent", id = "plan", by = "user" }));

        Assert.Null(rig.Handler.Store.Get("p-agent", "plan"));
        var events = Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent" })).GetProperty("events");
        Assert.Equal("dismissed", Assert.Single(events.EnumerateArray()).GetProperty("type").GetString());
    }

    // ---- the owner going away -----------------------------------------------------------------

    [Fact]
    public async Task OwnerExit_RemovesItsPanels_KeepsItsPins_AsClosed_AndWakesAWaiter()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        await CallAsync(rig, rig.Cli, "surface.post", new
        {
            @as = "p-agent", id = "progress", kind = "markdown", placement = "pinned", data = new { markdown = "3/5 done" },
            actions = new[] { new { id = "stop", label = "Stop" } },
        });
        var waiting = CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", waitMs = 60_000 });

        Assert.NotNull(rig.Processes.ProcessGone); // wired by the server, or no surface ever closes
        rig.Processes.ProcessGone!("p-agent");

        Assert.Empty(Result(await waiting.WaitAsync(Bound)).GetProperty("events").EnumerateArray());
        Assert.Null(rig.Handler.Store.Get("p-agent", "plan"));
        var pin = rig.Handler.Store.Get("p-agent", "progress")!;
        Assert.Equal("closed", pin.State);
        Assert.Empty(pin.Actions);
        Assert.Equal("closed", Reason(await CallAsync(rig, rig.Gui, "surface.action",
            new { ownerProcessId = "p-agent", id = "progress", actionId = "stop" })));
    }
}
