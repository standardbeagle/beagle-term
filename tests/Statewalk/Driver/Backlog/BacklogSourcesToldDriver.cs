using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/backlog-sources-told.kdl: BacklogRpcHandler with one project, a source that comes and goes, and windows that do too.
///
/// Bindings: adds and removes = backlog.addSource and backlog.removeSource; what the sources have to say about it (their Changed)
/// waits here until said… or forgotten. comes… and returns… = a new connection that subscribes (backlog.list) and reads backlog.sources, as the page does;
/// leaves… = CleanupClient, as the daemon calls it.
/// Observed: the list the window read or was last sent, and by reflection the last word the daemon keeps, which the wire never shows.
/// </summary>
sealed class BacklogSourcesToldDriver : IScenarioDriver, IBacklogSource
{
    public const string Fixture = "a-backlog-nobody-watches";
    private const string Project = "web";
    private static readonly FieldInfo Last =
        typeof(BacklogRpcHandler).GetField("_lastSourcesLine", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly string _home = Directory.CreateTempSubdirectory("sw-told-").FullName;
    private readonly BacklogSources _sources;
    private readonly BacklogRpcHandler _backlog;
    private readonly Queue<Action> _waiting = new();
    private readonly Peer _cli = new();
    private Peer? _window;
    private int _read;
    private string? _source;

    public BacklogSourcesToldDriver()
    {
        var projects = new ProjectRegistry(null, home: _home);
        projects.Record("/w/web", new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", "main", false, "example.invalid/acme/web"), opened: false);
        var service = new BacklogService(new BacklogStore(null), TimeProvider.System, maxRunning: 1) { NudgeOnChange = false };
        _sources = new BacklogSources(service, [this]) { PullOnAdd = false };
        _backlog = new BacklogRpcHandler(service, projects, _sources);
        var say = _sources.Changed!;
        _sources.Changed = () => _waiting.Enqueue(say);
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "adds":
                var added = await Rpc.CallAsync(_backlog, _cli, "backlog.addSource",
                    new JsonObject { ["project"] = Project, ["kind"] = Kind, ["settings"] = new JsonObject() });
                if (Rpc.Refusal(added) is { } notAdded) return notAdded;
                _source = added.GetProperty("result").GetProperty("source").GetProperty("id").GetString();
                return Reply.Done();
            case "removes":
                if (Rpc.Refusal(await Rpc.CallAsync(_backlog, _cli, "backlog.removeSource", new JsonObject { ["id"] = _source })) is { } notRemoved) return notRemoved;
                _source = null;
                return Reply.Done();
            case "saidThere" or "saidNone" or "saidToNobody" or "forgotten":
                if (_waiting.Count == 0) return Reply.Fault("the sources had nothing to say");
                var before = Told(_window);
                while (_waiting.TryDequeue(out var word)) word();
                return Told(_window) - before > 1 ? Reply.Fault("the same list went out twice") : Reply.Done();
            case "comesToNone" or "comesToIt" or "returnsToNone" or "returnsToIt":
                _window = new Peer();
                if (Rpc.Refusal(await Rpc.CallAsync(_backlog, _window, "backlog.list", new JsonObject { ["subscribe"] = true })) is { } deaf) return deaf;
                var list = await Rpc.CallAsync(_backlog, _window, "backlog.sources", []);
                if (Rpc.Refusal(list) is { } unread) return unread;
                _read = Count(list.GetProperty("result"));
                return Reply.Done();
            case "leavesNone" or "leavesIt":
                _backlog.CleanupClient(_window!.Client.Id);
                _window = null;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private static int Count(JsonElement holder) => holder.GetProperty("sources").GetArrayLength();

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Source" => _sources.List().Count == 0 ? "None" : "There",
        "Change" => _waiting.Count == 0 ? "Quiet" : "Made",
        "Last" => Last.GetValue(_backlog) is not string line ? "Nothing"
            : Count(JsonSerializer.Deserialize<JsonElement>(line).GetProperty("params")) == 0 ? "None" : "There",
        "Window" => _window is null ? "Away" : Listed(_window) == 0 ? "SeesNone" : "SeesIt",
        _ => $"no observation for {machine}",
    }));

    private static int Told(Peer? window) => window?.Notices.Count(n => n.GetProperty("method").GetString() == "backlog.sources") ?? 0;

    private int Listed(Peer window)
    {
        var said = window.Notices.Where(n => n.GetProperty("method").GetString() == "backlog.sources").ToList();
        return said.Count == 0 ? _read : Count(said[^1].GetProperty("params"));
    }

    public void Dispose()
    {
        _sources.Dispose();
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    // ---- the tracker: only its name is needed -----------------------------------------------------------------------

    public string Kind => "statewalk";
    public IReadOnlyList<SourceSetting> Settings => [];
    public string? CheckSettings(IReadOnlyDictionary<string, string> settings) => null;
    public Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct) => throw NotAsked();
    public Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct) => throw NotAsked();
    public Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) => throw NotAsked();
    public Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct) => throw NotAsked();
    public Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct) => throw NotAsked();
    public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) => null;
    private static InvalidOperationException NotAsked() => new("nothing here asks the tracker");
}
