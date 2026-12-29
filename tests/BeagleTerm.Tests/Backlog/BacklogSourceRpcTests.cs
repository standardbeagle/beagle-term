using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// <c>backlog.sources</c> / <c>backlog.addSource</c> / <c>backlog.removeSource</c>: a client names a project and an
/// adapter's settings; the daemon resolves the project, the core and the adapter judge the settings, a subscribed window
/// hears the change, and an imported item carries its source and lease on the wire (never the lease's grant).
/// </summary>
public sealed class BacklogSourceRpcTests : IDisposable
{
    private readonly TestTempDir _home = TestTempDir.Create("src-rpc-home");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly BacklogRpcHandler _handler;

    private sealed class OneItemSource : IBacklogSource
    {
        public string Kind => "fake";
        public IReadOnlyList<SourceSetting> Settings { get; } = [new("board", true, "which board")];
        public string? CheckSettings(IReadOnlyDictionary<string, string> settings) => null;
        public Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct) =>
            Task.FromResult(new SourcePull([new SourceItem("T-9", "Imported", "Imported\n\nbody", "https://fake.example/T-9", "high")], true));
        public Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct) =>
            Task.FromResult<SourceClaim>(new SourceClaim.Claimed(new SourceLease("secret-grant", null, TimeSpan.FromMinutes(5))));
        public Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) =>
            Task.FromResult<SourceRenewal>(new SourceRenewal.Renewed(new SourceLease(null, null, TimeSpan.FromMinutes(5))));
        public Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) => Task.FromResult("done");
        public Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct) => Task.FromResult("released");
        public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) => null;
    }

    public void Dispose() => _home.Dispose();

    public BacklogSourceRpcTests()
    {
        var projects = new ProjectRegistry(null, _time, home: _home.Path);
        projects.Record("/w/bt", new RepoIdentity(RepoIdentityStates.Repo, "/w/bt", "/w/bt", "main", false, "github.com/acme/beagle-term"), opened: false);
        var service = new BacklogService(new BacklogStore(null), _time, maxRunning: 2) { NudgeOnChange = false };
        var sources = new BacklogSources(service, [new OneItemSource()], _time) { PullOnAdd = false };
        _handler = new BacklogRpcHandler(service, projects, sources);
    }

    private sealed record Peer(ServerClient Client, MemoryStream Sink);

    private static Peer NewPeer()
    {
        var sink = new MemoryStream();
        return new Peer(new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private static JsonElement[] Frames(Peer p) =>
        Encoding.UTF8.GetString(p.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();

    private async Task<JsonElement> CallAsync(Peer peer, string method, object args)
    {
        peer.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await _handler.HandleAsync(method, peer.Client, request, CancellationToken.None);
        return Frames(peer).First(f => f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number);
    }

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) ? e.GetProperty("data").GetProperty("reason").GetString() : null;

    [Fact]
    public async Task AddSource_ResolvesTheProject_AndListsWithItsKinds()
    {
        var peer = NewPeer();
        var added = await CallAsync(peer, "backlog.addSource", new { project = "beagle-term", kind = "fake", settings = new { board = "main" } });
        var source = added.GetProperty("result").GetProperty("source");
        Assert.Equal("origin:github.com/acme/beagle-term", source.GetProperty("project").GetString());
        Assert.Equal("main", source.GetProperty("settings").GetProperty("board").GetString());
        Assert.Equal("claude", source.GetProperty("agent").GetString());

        var list = (await CallAsync(peer, "backlog.sources", new { })).GetProperty("result");
        Assert.Single(list.GetProperty("sources").EnumerateArray());
        var kind = Assert.Single(list.GetProperty("kinds").EnumerateArray());
        Assert.Equal("fake", kind.GetProperty("kind").GetString());
        Assert.True(kind.GetProperty("settings")[0].GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task AddSource_RefusesWhatItCannotPlaceOrJudge()
    {
        var peer = NewPeer();
        Assert.Equal("unknown-project", Reason(await CallAsync(peer, "backlog.addSource", new { project = "nope", kind = "fake", settings = new { board = "a" } })));
        Assert.Equal("unknown-kind", Reason(await CallAsync(peer, "backlog.addSource", new { project = "beagle-term", kind = "jira", settings = new { } })));
        Assert.Equal("bad-settings", Reason(await CallAsync(peer, "backlog.addSource", new { project = "beagle-term", kind = "fake", settings = new { } })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.addSource", new { project = "beagle-term", kind = "fake", settings = "board=a" })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.addSource", new { kind = "fake" })));
        Assert.Equal("not-found", Reason(await CallAsync(peer, "backlog.removeSource", new { id = "src_nope" })));
    }

    [Fact]
    public async Task UpdateSource_ChangesOnlyWhatItNames_AndSkippingPermissionsIsTheUsersAlone()
    {
        var peer = NewPeer();
        var rules = new[] { new { tag = "neon", agent = "agy", model = "gemini-4-neon-high" } };
        var source = (await CallAsync(peer, "backlog.addSource",
            new { project = "beagle-term", kind = "fake", settings = new { board = "main" }, model = "opus", rules })).GetProperty("result").GetProperty("source");
        var id = source.GetProperty("id").GetString();
        Assert.Equal("gemini-4-neon-high", source.GetProperty("rules")[0].GetProperty("model").GetString());

        async Task<JsonElement> Update(Peer by, object change) => (await CallAsync(by, "backlog.updateSource", change)).GetProperty("result").GetProperty("source");
        source = await Update(peer, new { id, effort = "high" });
        Assert.Equal(("opus", "high", 1), (source.GetProperty("model").GetString(), source.GetProperty("effort").GetString(), source.GetProperty("rules").GetArrayLength()));
        // Null is the default again, and not the same as absent.
        source = await Update(peer, new Dictionary<string, object?> { ["id"] = id, ["effort"] = null });
        Assert.Equal(("opus", false), (source.GetProperty("model").GetString(), source.TryGetProperty("effort", out _)));
        // Another agent does not keep the old one's model.
        source = await Update(peer, new { id, agent = "agy", rules = Array.Empty<object>() });
        Assert.Equal(("agy", false, false, 0),
            (source.GetProperty("agent").GetString(), source.TryGetProperty("model", out _), source.TryGetProperty("effort", out _), source.GetProperty("rules").GetArrayLength()));

        Assert.True(source.GetProperty("skipPermissions").GetBoolean());
        Assert.False((await Update(peer, new { id, skipPermissions = false })).GetProperty("skipPermissions").GetBoolean());
        Assert.Equal("window-only", Reason(await CallAsync(peer, "backlog.updateSource", new { id, skipPermissions = true })));
        Assert.Equal("window-only", Reason(await CallAsync(peer, "backlog.removeSource", new { id })));
        Assert.True((await Update(NewPeer(), new { id, skipPermissions = true, window = true })).GetProperty("skipPermissions").GetBoolean());

        Assert.Equal("not-found", Reason(await CallAsync(peer, "backlog.updateSource", new { id = "src_nope" })));
        Assert.Equal("bad-model", Reason(await CallAsync(peer, "backlog.updateSource", new { id, model = "opus" })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.updateSource", new { id, rules = new[] { new { tag = "x" } } })));
        Assert.Equal("bad-request", Reason(await CallAsync(peer, "backlog.updateSource", new { id, model = 4 })));
    }

    [Fact]
    public async Task AnImportedItem_CarriesItsSourceAndLease_ButNotTheGrant_AndSubscribersHearSources()
    {
        var window = NewPeer();
        await CallAsync(window, "backlog.list", new { subscribe = true });
        window.Sink.SetLength(0);
        var peer = NewPeer();
        var added = await CallAsync(peer, "backlog.addSource", new { project = "beagle-term", kind = "fake", settings = new { board = "main" } });
        var id = added.GetProperty("result").GetProperty("source").GetProperty("id").GetString();
        Assert.Contains(Frames(window), f => f.TryGetProperty("method", out var m) && m.GetString() == "backlog.sources");

        await _handler.Sources!.PullAsync(CancellationToken.None);
        var item = _handler.Service.List().Single();
        _handler.Service.Store.Put(item with
        {
            Lease = new BacklogLease("beagleterm@h/" + item.Id, "secret-grant", null, 300, DateTime.UtcNow, null, BacklogLease.Held),
        });
        var listed = (await CallAsync(peer, "backlog.list", new { })).GetProperty("result").GetProperty("items")[0];

        var src = listed.GetProperty("source");
        Assert.Equal("fake", src.GetProperty("kind").GetString());
        Assert.Equal("T-9", src.GetProperty("ref").GetString());
        Assert.Equal("https://fake.example/T-9", src.GetProperty("url").GetString());
        Assert.Equal(id, src.GetProperty("sourceId").GetString());
        Assert.Equal("held", listed.GetProperty("lease").GetProperty("state").GetString());
        Assert.DoesNotContain("secret-grant", listed.GetRawText());

        var removed = await CallAsync(peer, "backlog.removeSource", new { id });
        Assert.Equal(1, removed.GetProperty("result").GetProperty("dropped").GetInt32());
    }
}
