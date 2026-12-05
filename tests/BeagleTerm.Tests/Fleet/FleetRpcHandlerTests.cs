using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// <c>fleet.*</c> on the daemon, without a socket. On the owner (the local daemon): a holder is the
/// process its token proves, or a remote process a WINDOW speaks for; only the holder or the user
/// releases; a holder's exit releases; leases do not survive a restart, resources do. Elsewhere: the
/// request is handed to one window with the proven process id and never the token, the window's
/// answer is passed back (or reduced to a fixed reason), and the process's exit forwards a release.
/// </summary>
public sealed class FleetRpcHandlerTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagleterm-fleet-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly HashSet<string> _live = [];
    private readonly List<string> _issued = [];

    public void Dispose()
    {
        foreach (var pid in _issued) ProcessTokens.Revoke(pid);
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink)
    {
        public JsonElement[] Frames()
        {
            byte[] bytes;
            lock (Sink) bytes = Sink.ToArray();
            return Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
        }
    }

    private sealed class LockedStream(MemoryStream inner) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) { lock (inner) inner.Write(buffer, offset, count); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { lock (inner) inner.Write(buffer.Span); return ValueTask.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    private sealed class Rig : IDisposable
    {
        public DesktopChangeFeed Feed { get; } = new();
        public FleetRpcHandler Handler { get; }
        public EventBus Bus { get; } = new();
        public FleetLeaseTable? Table { get; }

        public Rig(FleetRpcHandlerTests t, bool owner, string? file = null, FakeTimeProvider? time = null)
        {
            var resources = new FleetResourceFile(file ?? Path.Combine(t._dir, "fleet-resources.json"));
            if (owner)
            {
                Table = new FleetLeaseTable(time ?? new FakeTimeProvider(), resources.Load());
                if (Table.Resources.Count == 0)
                {
                    Table.AddResource(new FleetResource("basebox-win", "e2e-windows"));
                    Table.AddResource(new FleetResource("basebox2-win", "e2e-windows"));
                }
            }
            Handler = new FleetRpcHandler(Table, owner ? resources : null, Feed, t._live.Contains, pid => "name of " + pid, time)
            {
                Bus = Bus,
            };
        }

        public Peer NewPeer()
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(new LockedStream(sink), new UTF8Encoding(false)) { AutoFlush = true });
            return new Peer(client, sink);
        }

        public Peer NewWindow()
        {
            var w = NewPeer();
            Assert.True(w.Client.TryDeclareWindow());
            Assert.True(Feed.Subscribe(w.Client.Id, window: true, line => w.Client.WriteLineAsync(line, CancellationToken.None)));
            return w;
        }

        public void Dispose() => Handler.Dispose();
    }

    /// <summary>A live terminal of this daemon and its token.</summary>
    private (string Pid, string Token) Terminal()
    {
        var pid = "p-" + Guid.NewGuid().ToString("N")[..10];
        _live.Add(pid);
        _issued.Add(pid);
        return (pid, ProcessTokens.Issue(pid));
    }

    private static int s_id;

    private static async Task<JsonElement> Call(Rig rig, Peer peer, string method, object args)
    {
        var id = Interlocked.Increment(ref s_id);
        var node = JsonSerializer.SerializeToNode(args)!.AsObject();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, node))!;
        var handled = rig.Handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hit = peer.Frames().FirstOrDefault(f => f.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
            if (hit.ValueKind != JsonValueKind.Undefined) { await handled.WaitAsync(Bound); return hit; }
            if (handled.IsFaulted) await handled; // a handler that threw shows its exception, not a timeout
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"no reply to {method}");
            await Task.Delay(10);
        }
    }

    private static string Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString()! : throw new Xunit.Sdk.XunitException("not an error: " + reply);

    private static JsonElement Lease(JsonElement reply) => reply.GetProperty("result").GetProperty("lease");

    // ---- the owner ----------------------------------------------------------------------------

    [Fact]
    public async Task ATerminal_LeasesAsItself_AndAClientWithNoTokenCannot()
    {
        using var rig = new Rig(this, owner: true);
        var (pid, token) = Terminal();
        var lease = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", reason = "e2e", callerToken = token }));
        Assert.Equal("held", lease.GetProperty("state").GetString());
        Assert.Equal("basebox-win", lease.GetProperty("resource").GetString());
        Assert.Equal("local", lease.GetProperty("holder").GetProperty("host").GetString());
        Assert.Equal(pid, lease.GetProperty("holder").GetProperty("processId").GetString());
        Assert.True(lease.GetProperty("mine").GetBoolean());

        Assert.Equal("no-identity", Reason(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows" })));
        Assert.Equal("unknown", Reason(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "mac", callerToken = token })));
    }

    [Fact]
    public async Task AnotherTerminal_CannotReleaseIt_TheUserCan()
    {
        using var rig = new Rig(this, owner: true);
        var (_, mine) = Terminal();
        var (_, theirs) = Terminal();
        var id = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = mine })).GetProperty("id").GetString();

        Assert.Equal("not-yours", Reason(await Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = id, callerToken = theirs })));
        // force "user" from a terminal is nothing: only a window is the user.
        Assert.Equal("not-yours", Reason(await Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = id, callerToken = theirs, force = "user" })));
        // A window without force does not end someone's lease by accident.
        var window = rig.NewWindow();
        Assert.Equal("no-identity", Reason(await Call(rig, window, "fleet.release", new { leaseId = id })));

        var released = await Call(rig, window, "fleet.release", new { leaseId = id, force = "user" });
        Assert.Equal(id, released.GetProperty("result").GetProperty("released")[0].GetProperty("id").GetString());
        Assert.Empty(rig.Table!.Leases());
    }

    /// <summary>
    /// A remote window (the user's phone, through the web host) declares itself with <c>remote: true</c>
    /// beside <c>window: true</c>. It is the user, but releasing another's lease as the user, or speaking
    /// for a remote host's process, is the desktop window's: the same requests a local window makes refuse.
    /// </summary>
    [Fact]
    public async Task ARemoteWindow_CannotReleaseAsTheUser_NorSpeakForAProcess()
    {
        using var rig = new Rig(this, owner: true);
        var (_, mine) = Terminal();
        var id = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = mine })).GetProperty("id").GetString();

        var phone = rig.NewPeer();
        Assert.Equal("no-identity", Reason(await Call(rig, phone, "fleet.release", new { leaseId = id, force = "user", window = true, remote = true })));
        Assert.True(phone.Client.IsWindow);
        Assert.False(phone.Client.IsLocalWindow);
        // A later plain declaration does not make it local: remote is sticky.
        Assert.Equal("no-identity", Reason(await Call(rig, phone, "fleet.release", new { leaseId = id, force = "user", window = true })));
        var behalf = new { host = "beagle@buildhost3:22", processId = "p-remote", name = "claude" };
        Assert.Equal("no-identity", Reason(await Call(rig, phone, "fleet.lease", new { target = "e2e-windows", onBehalfOf = behalf })));
        Assert.Single(rig.Table!.Leases());

        var released = await Call(rig, rig.NewWindow(), "fleet.release", new { leaseId = id, force = "user" });
        Assert.Equal(id, released.GetProperty("result").GetProperty("released")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task OnlyAWindow_SpeaksForARemoteProcess_AndNeverForALocalOne()
    {
        using var rig = new Rig(this, owner: true);
        var behalf = new { host = "beagle@buildhost3:22", processId = "p-remote", name = "claude" };
        Assert.Equal("no-identity", Reason(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", onBehalfOf = behalf })));
        var (_, token) = Terminal();
        // A terminal's connection is never a window, whatever it declares.
        Assert.Equal("no-identity", Reason(await Call(rig, rig.NewPeer(), "fleet.lease",
            new { target = "e2e-windows", onBehalfOf = behalf, window = true, callerToken = token })));

        var window = rig.NewPeer(); // declares itself with the request, as the GUI does
        Assert.Equal("bad-request", Reason(await Call(rig, window, "fleet.lease",
            new { target = "e2e-windows", window = true, onBehalfOf = new { host = "local", processId = "p-x" } })));
        var lease = Lease(await Call(rig, window, "fleet.lease", new { target = "e2e-windows", window = true, onBehalfOf = behalf }));
        Assert.Equal("beagle@buildhost3:22", lease.GetProperty("holder").GetProperty("host").GetString());
        Assert.Equal("claude", lease.GetProperty("holder").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AHoldersExit_ReleasesItsLeases_AndSaysWhy()
    {
        using var rig = new Rig(this, owner: true);
        var (pid, token) = Terminal();
        await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = token });
        var (_, other) = Terminal();
        var waiting = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = other }));
        Assert.Equal("queued", waiting.GetProperty("state").GetString());

        rig.Handler.OnProcessGone(pid);

        var released = Assert.Single(rig.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetReleased);
        Assert.Equal(pid, released.Subject.ProcessId);
        Assert.Contains("holder-exited", JsonSerializer.Serialize(released.Data));
        Assert.Equal("held", rig.Table!.Get(waiting.GetProperty("id").GetString()!)!.State);
        Assert.Contains(rig.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetQueued);
        Assert.Equal(2, rig.Bus.Recent(EventFilter.Everything).Count(e => e.Type == EventTypes.FleetLeased));
    }

    [Fact]
    public async Task Renew_WaitsForTheGrant_AndOnlyTheHolderMayRenew()
    {
        using var rig = new Rig(this, owner: true);
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        var held = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = a })).GetProperty("id").GetString();
        var queued = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = b })).GetProperty("id").GetString();
        Assert.Equal("not-yours", Reason(await Call(rig, rig.NewPeer(), "fleet.renew", new { leaseId = queued, callerToken = a })));

        var peer = rig.NewPeer();
        var renewing = Call(rig, peer, "fleet.renew", new { leaseId = queued, callerToken = b, waitMs = 20000 });
        await Task.Delay(50);
        Assert.False(renewing.IsCompleted);
        await Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = held, callerToken = a });
        Assert.Equal("held", Lease(await renewing.WaitAsync(Bound)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Resources_Persist_LeasesDoNot()
    {
        var file = Path.Combine(_dir, "fleet-resources.json");
        string leaseId;
        var (_, token) = Terminal();
        using (var first = new Rig(this, owner: true, file))
        {
            var added = await Call(first, first.NewPeer(), "fleet.addResource", new { name = "mac-mini", kind = "e2e-macos", capacity = 1 });
            Assert.Equal(3, added.GetProperty("result").GetProperty("resources").GetArrayLength());
            leaseId = Lease(await Call(first, first.NewPeer(), "fleet.lease", new { target = "mac-mini", callerToken = token })).GetProperty("id").GetString()!;
            Assert.Equal("in-use", Reason(await Call(first, first.NewPeer(), "fleet.removeResource", new { name = "mac-mini" })));
            Assert.Equal("invalid", Reason(await Call(first, first.NewPeer(), "fleet.addResource", new { name = "bad name", kind = "k" })));
        }
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(file + ".tmp"));

        // A restarted daemon: the same resources, no leases.
        using var second = new Rig(this, owner: true, file);
        var status = (await Call(second, second.NewPeer(), "fleet.status", new { })).GetProperty("result");
        Assert.Contains(status.GetProperty("resources").EnumerateArray(), r => r.GetProperty("name").GetString() == "mac-mini");
        Assert.Equal(0, status.GetProperty("leases").GetArrayLength());
        Assert.Equal("not-found", Reason(await Call(second, second.NewPeer(), "fleet.renew", new { leaseId, callerToken = token })));
    }

    [Fact]
    public async Task AnUnrenewedLease_IsSweptOnTheTimer()
    {
        var time = new FakeTimeProvider();
        using var rig = new Rig(this, owner: true, time: time);
        var (_, token) = Terminal();
        await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = token, ttlMs = 60_000 });
        time.Advance(TimeSpan.FromSeconds(45));
        Assert.Single(rig.Table!.Leases());
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Empty(rig.Table!.Leases());
        Assert.Contains("expired", JsonSerializer.Serialize(
            Assert.Single(rig.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetReleased).Data));
    }

    // ---- a daemon that does not own the table ---------------------------------------------------

    private static async Task<JsonElement> Requested(Peer window, int nth = 0, Task? pending = null)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var hits = window.Frames().Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested").ToArray();
            if (hits.Length > nth) return hits[nth].GetProperty("params");
            if (pending is { IsFaulted: true }) await pending;
            if (DateTime.UtcNow > deadline)
                throw new Xunit.Sdk.XunitException($"no fleet.forwardRequested; window saw [{string.Join(", ", window.Frames().Select(f => f.GetRawText()))}], request {pending?.Status}");
            await Task.Delay(10);
        }
    }

    private static Task Answer(Rig rig, Peer window, string forwardId, object answer)
    {
        var node = JsonSerializer.SerializeToNode(answer)!.AsObject();
        node["forwardId"] = forwardId;
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(999, "fleet.forwardResult", node))!;
        return rig.Handler.HandleAsync("fleet.forwardResult", window.Client, request, CancellationToken.None);
    }

    [Fact]
    public async Task Elsewhere_ALeaseGoesToTheWindow_AsTheProvenProcess_WithoutItsToken()
    {
        using var rig = new Rig(this, owner: false);
        Assert.False(rig.Handler.IsOwner);
        var (pid, token) = Terminal();
        var window = rig.NewWindow();
        var caller = rig.NewPeer();
        var replying = Call(rig, caller, "fleet.lease", new { target = "e2e-windows", reason = "e2e", callerToken = token, onBehalfOf = new { host = "x", processId = "p-forged" } });

        var req = await Requested(window, 0, replying);
        Assert.Equal("fleet.lease", req.GetProperty("method").GetString());
        Assert.Equal(pid, req.GetProperty("processId").GetString());
        Assert.Equal("name of " + pid, req.GetProperty("processName").GetString());
        var raw = req.GetRawText();
        Assert.DoesNotContain(token, raw);
        Assert.DoesNotContain("onBehalfOf", raw);
        Assert.DoesNotContain("p-forged", raw);
        Assert.Equal("e2e-windows", req.GetProperty("params").GetProperty("target").GetString());

        // A different client cannot settle it.
        var other = rig.NewWindow();
        await Answer(rig, other, req.GetProperty("forwardId").GetString()!, new { ok = true, result = new { lease = new { id = "evil" } } });
        await Answer(rig, window, req.GetProperty("forwardId").GetString()!, new { ok = true, result = new { lease = new { id = "lease-1", state = "held" } } });
        var reply = await replying.WaitAsync(Bound);
        Assert.Equal("lease-1", Lease(reply).GetProperty("id").GetString());

        // Its exit releases what it was granted, through a window (the newest: nothing holds the process).
        rig.Handler.OnProcessGone(pid);
        var release = await Requested(other);
        Assert.Equal("fleet.release", release.GetProperty("method").GetString());
        Assert.Equal(pid, release.GetProperty("processId").GetString());
        Assert.True(release.GetProperty("params").GetProperty("all").GetBoolean());
    }

    [Fact]
    public async Task Elsewhere_NoWindow_NoIdentity_AndAWindowsOwnWordsAreNotPassedOn()
    {
        using var rig = new Rig(this, owner: false);
        var (_, token) = Terminal();
        Assert.Equal("no-window", Reason(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", callerToken = token })));
        Assert.Equal("no-identity", Reason(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows" })));

        var window = rig.NewWindow();
        var replying = Call(rig, rig.NewPeer(), "fleet.status", new { });
        var req = await Requested(window);
        Assert.False(req.TryGetProperty("processId", out var unproven) && unproven.ValueKind == JsonValueKind.String);
        await Answer(rig, window, req.GetProperty("forwardId").GetString()!, new { ok = false, reason = "rm -rf / happened" });
        var reply = await replying.WaitAsync(Bound);
        Assert.Equal("failed", Reason(reply));
        Assert.DoesNotContain("rm -rf", reply.GetRawText());

        replying = Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = "lease-1", callerToken = token });
        req = await Requested(window, 1);
        await Answer(rig, window, req.GetProperty("forwardId").GetString()!, new { ok = false, reason = "not-yours" });
        Assert.Equal("not-yours", Reason(await replying.WaitAsync(Bound)));
    }
}
