using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Two daemons on one lease file, the first of which has lost its socket path (tests/Statewalk/models/fleet-displaced.kdl walks the
/// order of things). Here: what the model leaves out, and each rule by itself.
/// </summary>
public sealed class FleetDisplacedTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("fleet-displaced");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly HashSet<string> _live = [];
    private readonly List<IDisposable> _servers = [];

    private string Notes => Path.Combine(_dir.Path, "fleet-leases.notes");
    private FleetLeaseFile Leases => new(Path.Combine(_dir.Path, "fleet-leases.json"));

    public void Dispose()
    {
        foreach (var s in _servers) s.Dispose();
        foreach (var pid in _live) ProcessTokens.Revoke(pid);
        _dir.Dispose();
    }

    private (FleetRpcHandler Handler, FleetLeaseTable Table) Server()
    {
        var table = new FleetLeaseTable(_time, [new FleetResource("box-a", "e2e"), new FleetResource("box-b", "e2e")]);
        var handler = new FleetRpcHandler(table, new FleetResourceFile(Path.Combine(_dir.Path, "fleet-resources.json")), new DesktopChangeFeed(),
            _live.Contains, _ => null, _time);
        _servers.Add(handler);
        return (handler, table);
    }

    private (string Pid, string Token) Terminal()
    {
        var pid = "p-" + Guid.NewGuid().ToString("N")[..10];
        _live.Add(pid);
        return (pid, ProcessTokens.Issue(pid));
    }

    private static async Task<JsonElement> Call(FleetRpcHandler handler, string method, object args)
    {
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(new FleetRpcHandlerTests.LockedStream(sink), new UTF8Encoding(false)) { AutoFlush = true });
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;
        await handler.HandleAsync(method, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]).RootElement.Clone();
    }

    private static string? Reason(JsonElement frame) =>
        frame.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    private static async Task<string> Lease(FleetRpcHandler handler, string target, string token, long? ttlMs = null)
    {
        var frame = await Call(handler, "fleet.lease", new { target, callerToken = token, ttlMs });
        Assert.Null(Reason(frame));
        return frame.GetProperty("result").GetProperty("lease").GetProperty("id").GetString()!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the path was taken while a live upgrade had the writes held
    public async Task ADisplacedServer_NeverWritesTheTable_NorWhenItsUpgradeFails(bool duringHandover)
    {
        var (old, _) = Server();
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        var mine = await Lease(old, "box-a", a);
        if (duringHandover) Assert.True(old.HoldWrites());
        var (other, _) = Server();
        var theirs = await Lease(other, "box-b", b);

        old.GiveUp();
        old.ResumeWrites();
        await Call(old, "fleet.renew", new { leaseId = mine, callerToken = a });
        await Call(old, "fleet.release", new { leaseId = mine, callerToken = a });
        old.ResumeWrites();
        Assert.True(old.HoldWrites()); // an upgrade asked for over a connection it still has
        Assert.Equal([mine, theirs], Leases.Load().Select(l => l.Id));
    }

    [Fact]
    public async Task ReleasesExitsAndRenewals_ReachTheOtherServer_AndItsFile()
    {
        var (old, _) = Server();
        var (_, a) = Terminal();
        var (bPid, b) = Terminal();
        var released = await Lease(old, "box-a", a);
        var renewed = await Lease(old, "box-b", b);
        var (other, table) = Server();
        old.GiveUp();

        await Call(old, "fleet.release", new { leaseId = released, callerToken = a });
        await Call(old, "fleet.renew", new { leaseId = renewed, callerToken = b, ttlMs = 3_600_000, active = true });
        var until = _time.GetUtcNow() + TimeSpan.FromHours(1);
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Null(table.Get(released));
        Assert.Equal(until, table.Get(renewed)!.ExpiresAt);
        Assert.True(table.Get(renewed)!.Measured);
        Assert.Equal(renewed, Assert.Single(Leases.Load()).Id);

        old.OnProcessGone(bPid);
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Null(table.Get(renewed));
        Assert.Empty(Leases.Load());
        Assert.Empty(Directory.GetFiles(Notes));
        Assert.NotNull(other);
    }

    [Fact]
    public async Task AnEndWhileTheWritesWereHeld_IsToldOnceThePathIsLost()
    {
        var (old, _) = Server();
        var (pid, a) = Terminal();
        var lease = await Lease(old, "box-a", a);
        Assert.True(old.HoldWrites());
        var (_, table) = Server();
        old.OnProcessGone(pid);
        Assert.NotNull(table.Get(lease));

        old.GiveUp();
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Null(table.Get(lease));
    }

    [Fact]
    public async Task ADisplacedServer_RefusesNewLeasesAndResources_AndEndsWhatWaits()
    {
        var (old, oldTable) = Server();
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        var held = await Lease(old, "box-a", a);
        var waiting = await Lease(old, "box-a", b, ttlMs: 3_600_000);
        var (_, table) = Server();
        var poll = Call(old, "fleet.renew", new { leaseId = waiting, callerToken = b, waitMs = 20_000 });
        Assert.False(poll.IsCompleted);

        old.GiveUp();
        Assert.Equal("displaced", Reason(await poll));
        Assert.Equal("displaced", Reason(await Call(old, "fleet.lease", new { target = "box-b", callerToken = b })));
        Assert.Equal("displaced", Reason(await Call(old, "fleet.addResource", new { name = "box-c", kind = "e2e" })));
        Assert.Equal("displaced", Reason(await Call(old, "fleet.removeResource", new { name = "box-b" })));
        Assert.Equal(held, Assert.Single(oldTable.Leases()).Id);
        // Its waiter left the other server's line too, which would otherwise give it the machine next.
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Equal(held, Assert.Single(table.Leases()).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaiterThatWentOnToTheOtherServer_KeepsItsLeaseThere(bool wentOn)
    {
        var (old, _) = Server();
        var (_, a) = Terminal();
        var (_, b) = Terminal();
        var held = await Lease(old, "box-a", a);
        var waiting = await Lease(old, "box-a", b);
        var (other, table) = Server();
        // Before the first server notices: the holder releases, and the waiter renews, at the server that has the path now.
        await Call(other, "fleet.release", new { leaseId = held, callerToken = a });
        if (wentOn) await Call(other, "fleet.renew", new { leaseId = waiting, callerToken = b });
        Assert.Equal("held", table.Get(waiting)!.State);

        old.GiveUp();
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Equal(wentOn, table.Get(waiting) is not null);
    }

    [Fact]
    public async Task ANoteStillOwed_IsWrittenWhenTheServerStops()
    {
        var (old, _) = Server();
        var (_, a) = Terminal();
        var lease = await Lease(old, "box-a", a);
        var (_, table) = Server();
        old.GiveUp();
        File.WriteAllText(Notes, "in the way");
        await Call(old, "fleet.release", new { leaseId = lease, callerToken = a });
        File.Delete(Notes);
        old.Dispose();
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Null(table.Get(lease));
    }

    [Fact]
    public async Task ANoteThatCannotBeWritten_IsWrittenOnALaterSweep()
    {
        var (old, _) = Server();
        var (_, a) = Terminal();
        var lease = await Lease(old, "box-a", a, ttlMs: 3_600_000);
        var (_, table) = Server();
        old.GiveUp();
        File.WriteAllText(Notes, "in the way");
        await Call(old, "fleet.release", new { leaseId = lease, callerToken = a });
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.NotNull(table.Get(lease));

        File.Delete(Notes);
        _time.Advance(FleetRpcHandler.SweepEvery * 2);
        Assert.Null(table.Get(lease));
    }

    [Fact]
    public async Task ANoteTakenByAServerThatHandsOver_IsReadByTheNext()
    {
        var (old, _) = Server();
        var (_, a) = Terminal();
        var lease = await Lease(old, "box-a", a);
        var (other, _) = Server();
        old.GiveUp();
        Assert.True(other.HoldWrites());
        await Call(old, "fleet.release", new { leaseId = lease, callerToken = a });
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.NotEmpty(Directory.GetFiles(Notes));

        // As if it had taken the note just before it held its writes.
        Assert.Single(new FleetLeaseNotes(Notes).Take());
        var (_, next) = Server();
        Assert.NotNull(next.Get(lease));
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.Null(next.Get(lease));
        Assert.Empty(Directory.GetFiles(Notes));
    }

    [Fact]
    public async Task ANoteEndsNobodyElsesLease_AndWhatIsNoNoteIsRemoved()
    {
        var (_, a) = Terminal();
        var (server, table) = Server();
        var lease = await Lease(server, "box-a", a);
        var notes = new FleetLeaseNotes(Notes);
        notes.Write(new FleetLeaseNote(lease, FleetHolder.LocalHost, "p-other", Ended: true, _time.GetUtcNow()));
        File.WriteAllText(Path.Combine(Notes, "junk.note"), "{");
        File.WriteAllText(Path.Combine(Notes, "large.note"), new string(' ', (int)FleetLeaseNotes.MaxBytes + 1));
        _time.Advance(FleetRpcHandler.SweepEvery);
        Assert.NotNull(table.Get(lease));
        Assert.Empty(Directory.GetFiles(Notes));
    }

    [Fact]
    public void ANoteWrittenAfterOneWasTaken_IsKept()
    {
        var notes = new FleetLeaseNotes(Notes);
        var renewal = new FleetLeaseNote("lease-1", FleetHolder.LocalHost, "p-1", Ended: false, _time.GetUtcNow(), TimeSpan.FromMinutes(2));
        notes.Write(renewal);
        var first = Assert.Single(notes.Take());
        notes.Write(renewal with { Ended = true });
        notes.Done([first.File]);
        Assert.True(Assert.Single(notes.Take()).Note.Ended);
    }

    [Fact]
    public async Task AnOldRenewal_TakesNoTimeFromALease()
    {
        var (_, a) = Terminal();
        var (server, table) = Server();
        var lease = await Lease(server, "box-a", a);
        var before = table.Get(lease)!;
        table.Renew(lease, before.Holder, at: _time.GetUtcNow() - TimeSpan.FromMinutes(1));
        Assert.Equal(before.ExpiresAt, table.Get(lease)!.ExpiresAt);
        table.Renew(lease, before.Holder, at: _time.GetUtcNow() + TimeSpan.FromDays(1));
        Assert.Equal(before.ExpiresAt, table.Get(lease)!.ExpiresAt);
    }
}
