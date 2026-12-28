using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Projects;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/project-listed-once.kdl against a ProjectRegistry in memory with the daemon's rule (ProjectOffer), its home and temp
/// directories folders of the driver's own, on a test clock.
///
/// Bindings:
///   review…       ProjectRegistry.Review
///   gainsOrigin   ProjectRegistry.Record {opened: false} of the same folder with an origin, as a shell there reports it
///   files/clears  the reason "backlog" starts or stops naming the old key
/// Observed: whether the old key's entry is offered; whether there is a second entry; what the reason would answer.
/// </summary>
sealed class ProjectListedOnceDriver : IScenarioDriver
{
    public const string Fixture = "a-repository-that-gains-an-origin";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-listed-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ProjectRegistry _registry;
    private readonly string _folder;
    private string _key = "";
    private bool _item;

    public ProjectListedOnceDriver()
    {
        var tmp = Directory.CreateDirectory(Path.Combine(_root, "tmp")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(home, "app")).FullName;
        // The temp directory is the driver's own, so the home beside it is a real place.
        var offer = new ProjectOffer(new FolderPlaces([tmp], home));
        offer.Reasons.Add(new OfferReason("backlog", Keys: () => _item ? [_key] : []));
        _registry = new ProjectRegistry(null, _time, home: home, offer: offer);
    }

    public Task<Reply?> StartAsync()
    {
        _key = Record(origin: null, opened: true) ?? "";
        return Task.FromResult(_key.Length > 0 ? null : Reply.Fault("the fixture's project was not recorded"));
    }

    private string? Record(string? origin, bool opened) => _registry.Record(_folder,
        new RepoIdentity(RepoIdentityStates.Repo, _folder, _folder, "main", false, origin), opened);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "reviewOwn" or "reviewKept" or "reviewOutgrown": _registry.Review(); break;
            case "gainsOrigin":
                _time.Advance(ProjectRegistry.TouchInterval);
                Record("github.com/acme/app", opened: false);
                break;
            case "files": _item = true; break;
            case "clears": _item = false; break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        return Task.FromResult(Reply.Done());
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Entry" => _registry.Get(_key) is null ? Reply.Fault("the old key's entry is gone")
            : Reply.Ok(_registry.ListOffered().Any(e => e.Key == _key) ? "Listed" : "Unlisted"),
        "Origin" => Reply.Ok(_registry.ListOffered().Any(e => e.Key != _key) ? "Gained" : "None"),
        "Filed" => Reply.Ok(_item ? "Item" : "Nothing"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
