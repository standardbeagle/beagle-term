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
/// <c>fleet.*</c> on the daemon, without a socket. On the owner (the inventory's hub, else the local
/// daemon): a holder is the process its token proves, or a remote process a WINDOW speaks for; only the
/// holder or the user releases; a holder's exit releases; leases and resources survive a restart, the
/// leases on probation; no window is needed; a waiter that leaves loses its place. Elsewhere: the
/// request is handed to one window with the proven process id and never the token, the window's
/// answer is passed back (or reduced to a fixed reason), and the process's exit forwards a release.
/// </summary>
public sealed class FleetRpcHandlerTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly TestTempDir _dirTemp = TestTempDir.Create("fleet-tests");
    private string _dir => _dirTemp.Path;
    private readonly HashSet<string> _live = [];
    private readonly List<string> _issued = [];

    public void Dispose()
    {
        foreach (var pid in _issued) ProcessTokens.Revoke(pid);
        _dirTemp.Dispose();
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

    internal sealed class LockedStream(MemoryStream inner) : Stream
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

        public Rig(FleetRpcHandlerTests t, bool owner, string? file = null, FakeTimeProvider? time = null, FleetHome? home = null,
            Func<string, bool>? isLive = null, FleetAllocations? allocations = null)
        {
            var resources = new FleetResourceFile(file ?? Path.Combine(t._dir, "fleet-resources.json"));
            var hasTable = home?.MayOwn ?? owner;
            if (hasTable)
            {
                Table = new FleetLeaseTable(time ?? new FakeTimeProvider(), resources.Load());
                if (Table.Resources.Count == 0 && home is null)
                {
                    Table.AddResource(new FleetResource("basebox-win", "e2e-windows"));
                    Table.AddResource(new FleetResource("basebox2-win", "e2e-windows"));
                }
            }
            Handler = new FleetRpcHandler(Table, hasTable ? resources : null, Feed, isLive ?? t._live.Contains, pid => "name of " + pid, time, allocations, home: home)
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

    // ---- a release that names no lease -------------------------------------------------------------
    //
    // One terminal hosts many agents (a session's subagents share its terminal and its token), so a
    // release with no id ends the terminal's lease only when it is the only one. With several it is
    // refused and nothing ends: a bare release once ended two other agents' leases mid-run.

    [Fact]
    public async Task ReleaseOnly_WithOneLease_ReleasesIt_AndWithNoneReleasesNothing()
    {
        using var rig = new Rig(this, owner: true);
        var (_, token) = Terminal();
        var (_, other) = Terminal();
        var id = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = token })).GetProperty("id").GetString();
        var theirs = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox2-win", callerToken = other })).GetProperty("id").GetString();

        var released = (await Call(rig, rig.NewPeer(), "fleet.release", new { only = true, callerToken = token })).GetProperty("result").GetProperty("released");
        Assert.Equal(id, Assert.Single(released.EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(theirs, Assert.Single(rig.Table!.Leases()).Id);

        var none = (await Call(rig, rig.NewPeer(), "fleet.release", new { only = true, callerToken = token })).GetProperty("result").GetProperty("released");
        Assert.Equal(0, none.GetArrayLength());
        Assert.Equal(theirs, Assert.Single(rig.Table!.Leases()).Id);
        Assert.Equal("no-identity", Reason(await Call(rig, rig.NewPeer(), "fleet.release", new { only = true })));
    }

    [Fact]
    public async Task ReleaseOnly_WithSeveralLeases_RefusesAndListsThem_AndEveryOneStaysHeld()
    {
        using var rig = new Rig(this, owner: true);
        var (_, token) = Terminal();
        var a = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", reason = "e2e 1234", callerToken = token })).GetProperty("id").GetString()!;
        var b = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", reason = "build", callerToken = token })).GetProperty("id").GetString()!;
        var c = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", callerToken = token }));
        Assert.Equal("queued", c.GetProperty("state").GetString());
        var queued = c.GetProperty("id").GetString()!;

        var reply = await Call(rig, rig.NewPeer(), "fleet.release", new { only = true, callerToken = token });
        Assert.Equal("ambiguous", Reason(reply));
        var message = reply.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("holds 3 leases", message);
        Assert.Contains($"{a} on basebox-win: e2e 1234", message);
        Assert.Contains($"{b} on basebox2-win: build", message);
        Assert.Contains($"{queued} waiting for e2e-windows", message);
        Assert.Contains("bctl fleet release <id>", message);
        Assert.Equal(new[] { a, b, queued }, reply.GetProperty("error").GetProperty("data").GetProperty("leases").EnumerateArray().Select(e => e.GetString()!).ToArray());

        Assert.Equal(3, rig.Table!.Leases().Count);
        Assert.DoesNotContain(rig.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetReleased);
    }

    [Fact]
    public async Task ReleaseAll_StillReleasesEveryLeaseOfTheTerminal()
    {
        using var rig = new Rig(this, owner: true);
        var (_, token) = Terminal();
        var (_, other) = Terminal();
        await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = token });
        await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox2-win", callerToken = token });
        var theirs = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", callerToken = other })).GetProperty("id").GetString();

        var released = (await Call(rig, rig.NewPeer(), "fleet.release", new { all = true, callerToken = token })).GetProperty("result").GetProperty("released");
        Assert.Equal(2, released.GetArrayLength());
        var left = Assert.Single(rig.Table!.Leases());
        Assert.Equal(theirs, left.Id);
        Assert.Equal("held", left.State);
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
    public async Task ResourcesAndLeases_SurviveARestart_AndALeaseNobodyRenewsThenExpires()
    {
        var file = Path.Combine(_dir, "fleet-resources.json");
        string held, waiting, abandoned;
        var (_, token) = Terminal();
        var (_, other) = Terminal();
        var (_, gone) = Terminal();
        using (var first = new Rig(this, owner: true, file))
        {
            var added = await Call(first, first.NewPeer(), "fleet.addResource", new { name = "mac-mini", kind = "e2e-macos", capacity = 1 });
            Assert.Equal(3, added.GetProperty("result").GetProperty("resources").GetArrayLength());
            held = Lease(await Call(first, first.NewPeer(), "fleet.lease", new { target = "mac-mini", callerToken = token })).GetProperty("id").GetString()!;
            waiting = Lease(await Call(first, first.NewPeer(), "fleet.lease", new { target = "mac-mini", callerToken = other })).GetProperty("id").GetString()!;
            abandoned = Lease(await Call(first, first.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = gone })).GetProperty("id").GetString()!;
            Assert.Equal("in-use", Reason(await Call(first, first.NewPeer(), "fleet.removeResource", new { name = "mac-mini" })));
            Assert.Equal("invalid", Reason(await Call(first, first.NewPeer(), "fleet.addResource", new { name = "bad name", kind = "k" })));
        }
        Assert.True(File.Exists(file));
        Assert.False(File.Exists(FleetFiles.StagePath(file)));
        Assert.True(File.Exists(Path.Combine(_dir, "fleet-leases.json")));

        // A restarted owner (a live upgrade keeps the terminals): the same resources, the same leases, in the same order.
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var second = new Rig(this, owner: true, file, time);
        var status = (await Call(second, second.NewPeer(), "fleet.status", new { })).GetProperty("result");
        Assert.Contains(status.GetProperty("resources").EnumerateArray(), r => r.GetProperty("name").GetString() == "mac-mini");
        var leases = status.GetProperty("leases").EnumerateArray().ToDictionary(l => l.GetProperty("id").GetString()!);
        Assert.Equal("held", leases[held].GetProperty("state").GetString());
        Assert.Equal("mac-mini", leases[held].GetProperty("resource").GetString());
        Assert.Equal("queued", leases[waiting].GetProperty("state").GetString());
        Assert.Equal(1, leases[waiting].GetProperty("position").GetInt32());
        Assert.Equal("held", leases[abandoned].GetProperty("state").GetString());

        // Its holders renew as before; the one that never does loses its lease after the grace, as any unrenewed lease.
        time.Advance(FleetLeaseTable.RestoreGrace - TimeSpan.FromSeconds(30));
        Assert.Equal("held", Lease(await Call(second, second.NewPeer(), "fleet.renew", new { leaseId = held, callerToken = token })).GetProperty("state").GetString());
        Assert.Equal("queued", Lease(await Call(second, second.NewPeer(), "fleet.renew", new { leaseId = waiting, callerToken = other })).GetProperty("state").GetString());
        time.Advance(TimeSpan.FromSeconds(45));
        Assert.Null(second.Table!.Get(abandoned));
        Assert.NotNull(second.Table!.Get(held));
        await Call(second, second.NewPeer(), "fleet.release", new { leaseId = held, callerToken = token });
        Assert.Equal("held", second.Table!.Get(waiting)!.State);
    }

    [Fact]
    public async Task ADaemonThatHandsOver_DoesNotWriteItsLeasesOverTheNextOnes_AndSavesThemWhenItCarriesOn()
    {
        var file = Path.Combine(_dir, "fleet-resources.json");
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        using var old = new Rig(this, owner: true, file);
        await Call(old, old.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = a });
        var waiter = old.NewPeer();
        await Call(old, waiter, "fleet.lease", new { target = "basebox-win", callerToken = b, whileConnected = true });

        Assert.True(old.Handler.HoldWrites());
        using var next = new Rig(this, owner: true, file);
        var added = Lease(await Call(next, next.NewPeer(), "fleet.lease", new { target = "basebox2-win", callerToken = a })).GetProperty("id").GetString();
        // The connection ends with the old daemon, which shortens the lease it waited for in its own table.
        old.Handler.CleanupClient(waiter.Client.Id);

        IReadOnlyList<FleetLeaseRecord> Saved() => FleetLeaseFile.Beside(new FleetResourceFile(file)).Load();
        Assert.Contains(Saved(), l => l.Id == added);

        old.Handler.ResumeWrites();
        Assert.DoesNotContain(Saved(), l => l.Id == added);
        Assert.Equal(2, Saved().Count);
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

    [Fact]
    public async Task ACommandsSilence_ReachesTheDaemonThatJudgesIt_WithAnAddressForItsHolder_AndNotFromAnOldCopy()
    {
        var time = new FakeTimeProvider();
        using var hub = new Rig(this, owner: true, time: time);
        using var home = new Rig(this, owner: false, time: time);
        var (pid, token) = Terminal();
        var lease = Lease(await Call(hub, hub.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = token, ttlMs = 3_600_000 })).GetProperty("id").GetString();
        async Task<JsonElement> Row()
        {
            var status = (await Call(hub, hub.NewPeer(), "fleet.status", new { })).GetProperty("result");
            Assert.True((await Call(home, home.NewWindow(), "fleet.leaseRows", new { hub = "basehub", hubAddress = "me@basehub:22", status })).GetProperty("result").GetProperty("used").GetBoolean());
            return Assert.Single(status.GetProperty("leases").EnumerateArray());
        }
        // An older bctl reports nothing of its command.
        await Call(hub, hub.NewPeer(), "fleet.renew", new { leaseId = lease, callerToken = token });
        Assert.False((await Row()).GetProperty("measured").GetBoolean());

        await Call(hub, hub.NewPeer(), "fleet.renew", new { leaseId = lease, active = true, callerToken = token });
        var worked = time.GetUtcNow();
        time.Advance(FleetLeaseTable.QuietAfter);
        await Call(hub, hub.NewPeer(), "fleet.renew", new { leaseId = lease, active = false, callerToken = token });
        Assert.Equal(worked.ToUnixTimeMilliseconds(), (await Row()).GetProperty("quietSince").GetInt64());

        var seen = Assert.Single(home.Handler.CurrentLeases());
        Assert.Equal((true, worked, "basehub", "me@basehub:22", pid), (seen.Measured, seen.QuietSince!.Value, seen.Holder.Host, seen.Holder.Address, seen.Holder.ProcessId));
        // A window that stopped bringing it: still shown, no longer judged.
        time.Advance(FleetRpcHandler.MirrorFor + TimeSpan.FromSeconds(1));
        Assert.Empty(home.Handler.CurrentLeases());
        Assert.Single(home.Handler.PanelLeases());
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
        Assert.Equal("lease", req.GetProperty("plane").GetString());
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

    // ---- no window: the hub owns the table --------------------------------------------------------

    private string Inventory(string text)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "machines.kdl");
        File.WriteAllText(path, text);
        return path;
    }

    private const string HubInventory = """
        machine "hub-box"      { ssh "hub-box"; role "hub"; local #true }
        machine "builder"      { ssh "builder"; role "runner"; fit "cpu" }
        machine "basebox-win"  { ssh "basebox-win"; role "e2e"; kind "win-e2e" }
        machine "basebox2-win" { ssh "basebox2-win"; role "e2e"; kind "win-e2e" }
        """;

    [Fact]
    public async Task TheHub_LeasesRenewsAndReleases_WithNoWindowAttached()
    {
        // The hub's daemon is a WSL/SSH daemon, not the one beside a window — and no window is attached.
        // It used to answer every lease "no-window": the table lived only beside the window.
        var home = FleetHome.FromInventory(localMode: false, Inventory(HubInventory));
        Assert.True(home.Owns);
        Assert.True(home.Declared);
        using var rig = new Rig(this, owner: false, home: home);
        Assert.True(rig.Handler.IsOwner);
        Assert.False(rig.Feed.HasWindow);
        var (pid, token) = Terminal();

        var lease = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "win-e2e", reason = "e2e", callerToken = token }));
        Assert.Equal("held", lease.GetProperty("state").GetString());
        Assert.Equal("basebox-win", lease.GetProperty("resource").GetString());
        var id = lease.GetProperty("id").GetString()!;
        Assert.Equal("local", lease.GetProperty("holder").GetProperty("host").GetString());
        Assert.Equal(pid, lease.GetProperty("holder").GetProperty("processId").GetString());

        Assert.Equal("held", Lease(await Call(rig, rig.NewPeer(), "fleet.renew", new { leaseId = id, callerToken = token, ttlMs = 600_000 }))
            .GetProperty("state").GetString());
        var status = (await Call(rig, rig.NewPeer(), "fleet.status", new { callerToken = token })).GetProperty("result");
        Assert.True(Assert.Single(status.GetProperty("leases").EnumerateArray()).GetProperty("mine").GetBoolean());
        var released = (await Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = id, callerToken = token })).GetProperty("result");
        Assert.Equal(id, Assert.Single(released.GetProperty("released").EnumerateArray()).GetProperty("id").GetString());
        Assert.Empty(rig.Table!.Leases());

        var answer = (await Call(rig, rig.NewPeer(), "fleet.home", new { })).GetProperty("result");
        Assert.True(answer.GetProperty("owner").GetBoolean());
        Assert.True(answer.GetProperty("declared").GetBoolean());
    }

    [Fact]
    public void TheHome_IsTheHubByAddress_ElseTheWindowsDaemon()
    {
        const string named = """
            machine "hub-box" { ssh "hub-box"; role "hub" }
            machine "basebox-win" { ssh "basebox-win"; role "e2e"; kind "win-e2e" }
            """;
        void Now(Action a) => a();
        // The hub, recognised by address: owns, without a window.
        var hub = FleetHome.FromInventory(localMode: false, Inventory(named), isMe: ssh => ssh == "hub-box", background: a => { Now(a); return Task.CompletedTask; });
        Assert.True(hub.Owns);
        Assert.Equal(["basebox-win"], hub.Seeds.Select(r => r.Name));
        // The window's own daemon, with a hub named elsewhere: forwards like any other host.
        var window = FleetHome.FromInventory(localMode: true, Inventory(named), isMe: _ => false, background: a => { Now(a); return Task.CompletedTask; });
        Assert.True(window.Decided.IsCompleted);
        Assert.False(window.Owns);
        // No hub named (or no inventory): the window's daemon, as before.
        Assert.True(FleetHome.FromInventory(localMode: true, Inventory("machine \"b\" { ssh \"b\"; role \"runner\" }")).Owns);
        Assert.False(FleetHome.FromInventory(localMode: false, Path.Combine(_dir, "missing.kdl")).Owns);
        Assert.True(FleetHome.FromInventory(localMode: true, null).Owns);
    }

    // ---- a waiter that leaves ---------------------------------------------------------------------

    [Fact]
    public async Task AWaiterKilledWhileQueued_LosesItsPlace_AndTheNextInLineGetsTheMachine()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var rig = new Rig(this, owner: true, time: time);
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        var (_, c) = Terminal();
        var held = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = a })).GetProperty("id").GetString()!;
        // b's `bctl fleet lease` waits on its own connection, and is killed there.
        var killed = rig.NewPeer();
        var lost = Lease(await Call(rig, killed, "fleet.lease", new { target = "basebox-win", callerToken = b, ttlMs = 120_000, whileConnected = true }));
        Assert.Equal("queued", lost.GetProperty("state").GetString());
        var next = Lease(await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = c, ttlMs = 120_000 })).GetProperty("id").GetString()!;

        rig.Handler.CleanupClient(killed.Client.Id);
        time.Advance(FleetRpcHandler.WaiterGoneGrace + FleetRpcHandler.SweepEvery);
        // Well inside its two-minute TTL, the dead waiter's request is gone.
        Assert.Null(rig.Table!.Get(lost.GetProperty("id").GetString()!));

        await Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = held, callerToken = a });
        Assert.Equal("held", rig.Table!.Get(next)!.State);
        Assert.Contains(rig.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetReleased
            && JsonSerializer.Serialize(e.Data).Contains("expired"));
    }

    [Fact]
    public async Task AWaiterThatRedials_KeepsItsPlace_AndOneThatNeverTiedItKeepsItForItsTtl()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var rig = new Rig(this, owner: true, time: time);
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        var (_, mcp) = Terminal();
        await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = a });
        var first = rig.NewPeer();
        var redialled = Lease(await Call(rig, first, "fleet.lease", new { target = "basebox-win", callerToken = b, whileConnected = true })).GetProperty("id").GetString()!;
        // An MCP tool call leaves its lease queued on purpose and comes back on a new connection.
        var oneShot = rig.NewPeer();
        var parked = Lease(await Call(rig, oneShot, "fleet.lease", new { target = "basebox-win", callerToken = mcp })).GetProperty("id").GetString()!;

        rig.Handler.CleanupClient(first.Client.Id);
        rig.Handler.CleanupClient(oneShot.Client.Id);
        time.Advance(TimeSpan.FromSeconds(5));
        // The socket broke; bctl dials again and renews from the new connection.
        Assert.Equal("queued", Lease(await Call(rig, rig.NewPeer(), "fleet.renew", new { leaseId = redialled, callerToken = b, whileConnected = true }))
            .GetProperty("state").GetString());
        time.Advance(FleetRpcHandler.WaiterGoneGrace + FleetRpcHandler.SweepEvery);
        Assert.NotNull(rig.Table!.Get(redialled));
        Assert.NotNull(rig.Table!.Get(parked));
    }

    [Fact]
    public async Task ATerminalThatExitsWhileItsLeaseIsBeingGranted_HoldsNothing()
    {
        // The exit lands between the proof that the caller is live and the table taking its request: ProcessGone ends
        // the holder's leases — none yet — and the lease it then got stood for its TTL, held by nobody.
        var (pid, token) = Terminal();
        FleetRpcHandler? handler = null;
        bool Live(string p)
        {
            if (p != pid || !_live.Contains(p)) return _live.Contains(p);
            // The first look says live; then the process leaves the index and ProcessGone runs, before the table is asked.
            _live.Remove(p);
            handler!.OnProcessGone(p);
            return true;
        }
        using var rig = new Rig(this, owner: true, isLive: Live);
        handler = rig.Handler;

        var reply = await Call(rig, rig.NewPeer(), "fleet.lease", new { target = "basebox-win", callerToken = token });
        Assert.Equal("no-identity", Reason(reply));
        Assert.Empty(rig.Table!.Leases());
        Assert.Contains("holder-exited", JsonSerializer.Serialize(
            Assert.Single(rig.Bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetReleased).Data));
    }

    [Fact]
    public async Task Elsewhere_AWaiterThatRedials_KeepsItsPlace_WhenItsOldConnectionIsCleanedUpDuringTheNewOnesLongPoll()
    {
        // The old connection's cleanup runs after a bounded drain, so it lands while the renew from the new connection
        // is still long-polling the owner (25 s): it used to find the lease tied to the old connection and give the
        // place up after the 20 s grace, under the poll.
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var rig = new Rig(this, owner: false, time: time);
        var (_, token) = Terminal();
        var window = rig.NewWindow();
        var broken = rig.NewPeer();
        var leasing = Call(rig, broken, "fleet.lease", new { target = "e2e-windows", callerToken = token, whileConnected = true });
        var req = await Requested(window, 0, leasing);
        await Answer(rig, window, req.GetProperty("forwardId").GetString()!, new { ok = true, result = new { lease = new { id = "lease-9", state = "queued" } } });
        await leasing.WaitAsync(Bound);

        var renewing = Call(rig, rig.NewPeer(), "fleet.renew", new { leaseId = "lease-9", callerToken = token, waitMs = 25_000, whileConnected = true });
        var renew = await Requested(window, 1, renewing);
        rig.Handler.CleanupClient(broken.Client.Id);
        time.Advance(FleetRpcHandler.WaiterGoneGrace + TimeSpan.FromSeconds(1));
        await Task.Delay(200);
        Assert.DoesNotContain(window.Frames(), f => f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested"
            && f.GetProperty("params").GetProperty("method").GetString() == "fleet.release");

        await Answer(rig, window, renew.GetProperty("forwardId").GetString()!, new { ok = true, result = new { lease = new { id = "lease-9", state = "queued" } } });
        await renewing.WaitAsync(Bound);
    }

    [Fact]
    public async Task Elsewhere_AReservationWhoseHolderExitsWhileItIsWithTheOwner_IsGivenUp()
    {
        // fleet.reserve waits on the aggregator for up to 80 s. A holder that exited meanwhile found nothing recorded to
        // give up, and the reservation — which has no TTL — stood until the aggregator's daemon exited.
        using var rig = new Rig(this, owner: false,
            allocations: await FleetAllocationRpcTests.NewAllocations(new FleetAllocationRpcTests.FakeLauncher(), aggregates: false));
        var (pid, token) = Terminal();
        var window = rig.NewWindow();
        var reserving = Call(rig, rig.NewPeer(), "fleet.reserve", new { machine = "builder", cores = 2, callerToken = token });
        var req = await Requested(window, 0, reserving);
        _live.Remove(pid);
        rig.Handler.OnProcessGone(pid);
        await Answer(rig, window, req.GetProperty("forwardId").GetString()!, new { ok = true, result = new { allocation = new { id = "h-1" } } });
        await reserving.WaitAsync(Bound);

        var undo = await Requested(window, 1);
        Assert.Equal("fleet.unreserve", undo.GetProperty("method").GetString());
        Assert.Equal(pid, undo.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task Elsewhere_AWaiterKilledWhileQueued_GivesItsPlaceUpOnTheOwner()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var rig = new Rig(this, owner: false, time: time);
        var (pid, token) = Terminal();
        var window = rig.NewWindow();
        var killed = rig.NewPeer();
        var replying = Call(rig, killed, "fleet.lease", new { target = "e2e-windows", callerToken = token, whileConnected = true });
        var req = await Requested(window, 0, replying);
        // The tie is this daemon's to keep: it is not passed on (the owner would tie it to the window's connection).
        Assert.False(req.GetProperty("params").TryGetProperty("whileConnected", out _));
        await Answer(rig, window, req.GetProperty("forwardId").GetString()!, new { ok = true, result = new { lease = new { id = "lease-9", state = "queued" } } });
        await replying.WaitAsync(Bound);

        rig.Handler.CleanupClient(killed.Client.Id);
        time.Advance(FleetRpcHandler.WaiterGoneGrace);
        var release = await Requested(window, 1);
        Assert.Equal("fleet.release", release.GetProperty("method").GetString());
        Assert.Equal(pid, release.GetProperty("processId").GetString());
        Assert.Equal("lease-9", release.GetProperty("params").GetProperty("leaseId").GetString());
    }

    private async Task<Rig> ElsewhereAsync(FakeTimeProvider? time = null, Func<string, bool>? isLive = null) => new(this, owner: false, time: time, isLive: isLive,
        allocations: await FleetAllocationRpcTests.NewAllocations(new FleetAllocationRpcTests.FakeLauncher(), aggregates: false));

    private static void AssertGivesUpAll(JsonElement asked, string pid)
    {
        Assert.Equal("fleet.unreserve", asked.GetProperty("method").GetString());
        Assert.Equal(pid, asked.GetProperty("processId").GetString());
        Assert.True(asked.GetProperty("params").GetProperty("all").GetBoolean());
    }

    /// <summary>
    /// The window that was asked closed before it answered, and the owner had granted the reservation: it has no TTL, and nothing
    /// here knew of it. The terminal's exit gives it back.
    /// </summary>
    [Fact]
    public async Task Elsewhere_AReservationThatGotNoAnswer_EndsWithItsTerminal()
    {
        using var rig = await ElsewhereAsync();
        var (pid, token) = Terminal();
        var first = rig.NewWindow();
        var reserving = Call(rig, rig.NewPeer(), "fleet.reserve", new { machine = "another", kind = "build", callerToken = token });
        await Requested(first, 0, reserving);
        var second = rig.NewWindow();
        rig.Feed.Unsubscribe(first.Client.Id);
        rig.Handler.CleanupClient(first.Client.Id);
        Assert.Equal("window-gone", Reason(await reserving.WaitAsync(Bound)));

        _live.Remove(pid);
        rig.Handler.OnProcessGone(pid);

        AssertGivesUpAll(await Requested(second, 0), pid);
    }

    /// <summary>
    /// No window was there when the terminal ended, or the one that was could not reach the owner. The give-back is kept, and
    /// every window that appears is asked once: each knows its own owner. The terminal came from the daemon before a live
    /// upgrade, so this one never saw it reserve.
    /// </summary>
    [Fact]
    public async Task Elsewhere_AGiveBackNoWindowCarried_IsAskedAgain_UntilEachHas()
    {
        var time = new FakeTimeProvider();
        using var rig = await ElsewhereAsync(time);
        const string pid = "p-adopted";
        rig.Handler.OnProcessesAdopted([pid]);
        rig.Handler.OnProcessGone(pid);
        await rig.Handler.GivenBack.WaitAsync(Bound);

        var window = rig.NewWindow();
        time.Advance(FleetRpcHandler.OwedRetryEvery);
        var asked = await Requested(window, 0);
        AssertGivesUpAll(asked, pid);
        await Answer(rig, window, asked.GetProperty("forwardId").GetString()!, new { ok = false, reason = "unreachable" });
        await rig.Handler.GivenBack.WaitAsync(Bound);

        time.Advance(FleetRpcHandler.OwedRetryEvery);
        asked = await Requested(window, 1);
        AssertGivesUpAll(asked, pid);
        await Answer(rig, window, asked.GetProperty("forwardId").GetString()!, new { ok = true, result = new { released = Array.Empty<object>() } });
        await rig.Handler.GivenBack.WaitAsync(Bound);

        var another = rig.NewWindow();
        time.Advance(FleetRpcHandler.OwedRetryEvery);
        AssertGivesUpAll(await Requested(another, 0), pid);
        Assert.Equal(2, window.Frames().Count(f => f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested"));
    }

    private static int Forwards(Peer window, string method) => window.Frames().Count(f =>
        f.TryGetProperty("method", out var m) && m.GetString() == "fleet.forwardRequested" && f.GetProperty("params").GetProperty("method").GetString() == method);

    private static readonly object Reserved = new { ok = true, result = new { allocation = new { id = "fa-2", state = "running" } } };

    /// <summary>
    /// A chat that rested runs again under its id. A give-back of what it had before names everything the id holds: the one
    /// still owed must not end what it reserved since, through this window or one that appears later.
    /// </summary>
    [Fact]
    public async Task Elsewhere_ATerminalThatRunsAgainAndReserves_IsNotGivenBack()
    {
        var time = new FakeTimeProvider();
        using var rig = await ElsewhereAsync(time);
        var (pid, token) = Terminal();
        rig.Handler.OnProcessesAdopted([pid]);
        _live.Remove(pid);
        rig.Handler.OnProcessGone(pid);
        await rig.Handler.GivenBack.WaitAsync(Bound);

        _live.Add(pid);
        var window = rig.NewWindow();
        var reserving = Call(rig, rig.NewPeer(), "fleet.reserve", new { machine = "another", kind = "build", callerToken = token });
        var asked = await Requested(window, 0, reserving);
        Assert.Equal("fleet.reserve", asked.GetProperty("method").GetString());
        await Answer(rig, window, asked.GetProperty("forwardId").GetString()!, Reserved);
        await reserving.WaitAsync(Bound);

        var another = rig.NewWindow();
        rig.Handler.RetryOwed();
        await rig.Handler.GivenBack.WaitAsync(Bound);
        Assert.Equal(0, Forwards(window, "fleet.unreserve") + Forwards(another, "fleet.unreserve"));

        // Its next exit gives back both.
        _live.Remove(pid);
        rig.Handler.OnProcessGone(pid);
        AssertGivesUpAll(await Requested(another, 0), pid);
    }

    /// <summary>It runs again and exits just as its give-back is taken for no longer needed: the exit found no record, so the give-back stands.</summary>
    [Fact]
    public async Task Elsewhere_ATerminalThatExitsAgainAsItsGiveBackIsDropped_IsStillGivenBack()
    {
        var (pid, _) = Terminal();
        Rig? rig = null;
        var exitsNow = false;
        bool Live(string id)
        {
            if (!exitsNow || id != pid) return _live.Contains(id);
            exitsNow = false;
            _live.Remove(pid);
            rig!.Handler.OnProcessGone(pid);
            return true; // what was true when it was asked
        }
        using var elsewhere = rig = await ElsewhereAsync(isLive: Live);
        rig.Handler.OnProcessesAdopted([pid]);
        _live.Remove(pid);
        rig.Handler.OnProcessGone(pid);
        await rig.Handler.GivenBack.WaitAsync(Bound);

        _live.Add(pid);
        var window = rig.NewWindow();
        exitsNow = true;
        rig.Handler.RetryOwed();
        AssertGivesUpAll(await Requested(window, 0), pid);
    }

    /// <summary>A give-back that a window already has is over before the new reservation is asked for, so it cannot end that one.</summary>
    [Fact]
    public async Task Elsewhere_AReservationWaitsForTheGiveBackOnItsWay()
    {
        using var rig = await ElsewhereAsync();
        var (pid, token) = Terminal();
        var window = rig.NewWindow();
        rig.Handler.OnProcessesAdopted([pid]);
        _live.Remove(pid);
        rig.Handler.OnProcessGone(pid);
        var givingBack = await Requested(window, 0);
        AssertGivesUpAll(givingBack, pid);

        _live.Add(pid);
        var reserving = Call(rig, rig.NewPeer(), "fleet.reserve", new { machine = "another", kind = "build", callerToken = token });
        Assert.Equal(0, Forwards(window, "fleet.reserve"));
        await Answer(rig, window, givingBack.GetProperty("forwardId").GetString()!, new { ok = true, result = new { released = Array.Empty<object>() } });

        var asked = await Requested(window, 1, reserving);
        Assert.Equal("fleet.reserve", asked.GetProperty("method").GetString());
        await Answer(rig, window, asked.GetProperty("forwardId").GetString()!, Reserved);
        await reserving.WaitAsync(Bound);
    }

    /// <summary>A live upgrade takes a terminal out of the index while its request is with a window. It runs on, with what it reserved.</summary>
    [Fact]
    public async Task Elsewhere_ATerminalHandedOverWhileItReserves_KeepsItsReservation()
    {
        using var rig = await ElsewhereAsync();
        var (pid, token) = Terminal();
        var window = rig.NewWindow();
        var reserving = Call(rig, rig.NewPeer(), "fleet.reserve", new { machine = "another", kind = "build", callerToken = token });
        var asked = await Requested(window, 0, reserving);
        rig.Handler.OnProcessesHandedOver([pid]);
        _live.Remove(pid);
        await Answer(rig, window, asked.GetProperty("forwardId").GetString()!, Reserved);
        await reserving.WaitAsync(Bound);

        rig.Handler.RetryOwed();
        await rig.Handler.GivenBack.WaitAsync(Bound);
        Assert.Equal(0, Forwards(window, "fleet.unreserve"));
    }

    [Fact]
    public async Task Elsewhere_ReleaseOnly_IsPassedOn_TheRefusalNamesTheLeases_AndWhatItEndedIsForgotten()
    {
        using var rig = new Rig(this, owner: false);
        var (pid, token) = Terminal();
        var window = rig.NewWindow();
        var n = 0;
        async Task<JsonElement> Forwarded(Task pending, object answer)
        {
            var req = await Requested(window, n++, pending);
            await Answer(rig, window, req.GetProperty("forwardId").GetString()!, answer);
            return req;
        }

        foreach (var id in new[] { "lease-1", "lease-2" })
        {
            var leasing = Call(rig, rig.NewPeer(), "fleet.lease", new { target = "e2e-windows", callerToken = token });
            await Forwarded(leasing, new { ok = true, result = new { lease = new { id, state = "held" } } });
            await leasing.WaitAsync(Bound);
        }

        // Two leases on the owner: it refuses, and this daemon reads them back to name them.
        var refusing = Call(rig, rig.NewPeer(), "fleet.release", new { only = true, callerToken = token });
        var release = await Forwarded(refusing, new { ok = false, reason = "ambiguous" });
        Assert.Equal("fleet.release", release.GetProperty("method").GetString());
        Assert.True(release.GetProperty("params").GetProperty("only").GetBoolean());
        Assert.False(release.GetProperty("params").TryGetProperty("all", out _));
        var status = await Forwarded(refusing, new
        {
            ok = true,
            result = new
            {
                leases = new object[]
                {
                    new { id = "lease-1", resource = "basebox-win", target = "e2e-windows", state = "held", reason = "e2e 1234", mine = true },
                    new { id = "lease-2", resource = "basebox2-win", target = "e2e-windows", state = "held", mine = true },
                    new { id = "lease-x", resource = "basebox3-win", target = "e2e-windows", state = "held", mine = false },
                },
            },
        });
        Assert.Equal("fleet.status", status.GetProperty("method").GetString());
        Assert.Equal(pid, status.GetProperty("processId").GetString());
        var refused = await refusing.WaitAsync(Bound);
        Assert.Equal("ambiguous", Reason(refused));
        var message = refused.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("lease-1 on basebox-win: e2e 1234", message);
        Assert.Contains("lease-2 on basebox2-win", message);
        Assert.DoesNotContain("lease-x", message);

        // By id, then the one left with no id: both are forgotten, so the exit forwards nothing.
        var byId = Call(rig, rig.NewPeer(), "fleet.release", new { leaseId = "lease-2", callerToken = token });
        await Forwarded(byId, new { ok = true, result = new { released = new[] { new { id = "lease-2" } } } });
        await byId.WaitAsync(Bound);
        var only = Call(rig, rig.NewPeer(), "fleet.release", new { only = true, callerToken = token });
        await Forwarded(only, new { ok = true, result = new { released = new[] { new { id = "lease-1" } } } });
        Assert.Equal("lease-1", (await only.WaitAsync(Bound)).GetProperty("result").GetProperty("released")[0].GetProperty("id").GetString());

        var before = window.Frames().Length;
        rig.Handler.OnProcessGone(pid); // decides synchronously whether anything is left to release
        await Task.Delay(100);
        Assert.Equal(before, window.Frames().Length);
    }
}
