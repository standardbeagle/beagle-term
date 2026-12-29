using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/project-listed-once.kdl against a ProjectRegistry and a BacklogService in memory with the daemon's rule (ProjectOffer), the
/// home and temp directories folders of the driver's own, on a test clock.
///
/// Bindings:
///   review…           ProjectRegistry.Review, which has the backlog move its items (BacklogService.MoveProject)
///   originChanges     ProjectRegistry.Record {opened: false} of the same folder with another origin, as a shell there reports it
///   files             BacklogService.Add under the old key
///   filesFromFolder   BacklogService.Add under the project ProjectRegistry.Find names for the folder
///   clears            BacklogService.Remove
///   fails/worksAgain  the backlog's move throws, as it does when its file can't be written, or works again
/// Observed: whether the old key's entry is offered; whether there is another entry; the key the item is filed under.
/// </summary>
sealed class ProjectListedOnceDriver : IScenarioDriver
{
    public const string Fixture = "a-repository-whose-origin-changes";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-listed-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ProjectRegistry _registry;
    private readonly BacklogService _backlog;
    private readonly string _folder;
    private string _key = "";
    private bool _fails;

    public ProjectListedOnceDriver()
    {
        var tmp = Directory.CreateDirectory(Path.Combine(_root, "tmp")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(home, "app")).FullName;
        _backlog = new BacklogService(new BacklogStore(null), _time, maxRunning: 1) { NudgeOnChange = false };
        // The temp directory is the driver's own, so the home beside it is a real place.
        var offer = new ProjectOffer(new FolderPlaces([tmp], home), _ => DateTime.UnixEpoch);
        offer.Reasons.Add(new OfferReason("backlog", Keys: () => _backlog.List().Select(i => i.Project), Move: m =>
        {
            if (_fails) throw new IOException("the backlog could not be saved");
            _backlog.MoveProject(m.From, m.To, m.ToName);
        }));
        _registry = new ProjectRegistry(null, _time, home: home, offer: offer);
    }

    public Task<Reply?> StartAsync()
    {
        _key = Record("github.com/acme/app-private", opened: true) ?? "";
        return Task.FromResult(_key.Length > 0 ? null : Reply.Fault("the fixture's project was not recorded"));
    }

    private string? Record(string? origin, bool opened) => _registry.Record(_folder,
        new RepoIdentity(RepoIdentityStates.Repo, _folder, _folder, "main", false, origin), opened);

    private void Add(string key) =>
        _backlog.Add(new BacklogService.AddRequest(key, "app", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null));

    public void Dispose()
    {
        _backlog.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "reviewOwn" or "reviewMoves" or "reviewStuck" or "reviewOutgrown": _registry.Review(); break;
            case "originChanges":
                _time.Advance(ProjectRegistry.TouchInterval);
                Record("github.com/acme/app", opened: false);
                // What is filed moves once the old key has been out of use for a while.
                _time.Advance(ProjectOffer.MoveAfter);
                break;
            case "files": Add(_key); break;
            case "filesFromFolder": Add(_registry.Find(_folder).Entry!.Key); break;
            case "clears": _backlog.Remove(_backlog.List()[0].Id); break;
            case "fails": _fails = true; break;
            case "worksAgain": _fails = false; break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        return Task.FromResult(Reply.Done());
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Entry" => _registry.Get(_key) is null ? Reply.Fault("the old key's entry is gone")
            : Reply.Ok(_registry.ListOffered().Any(e => e.Key == _key) ? "Listed" : "Unlisted"),
        "Origin" => Reply.Ok(_registry.ListOffered().Any(e => e.Key != _key) ? "Another" : "First"),
        "Filed" => Reply.Ok(_backlog.List() is not [var item] ? "Nothing" : item.Project == _key ? "Old" : "New"),
        "Backlog" => Reply.Ok(_fails ? "Fails" : "Works"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
