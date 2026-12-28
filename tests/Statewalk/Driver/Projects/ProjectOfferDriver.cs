using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Projects;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/project-offer.kdl against a ProjectRegistry in memory with the daemon's rule (ProjectOffer), its temp directory and
/// home directory folders of the driver's own, on a test clock.
///
/// Bindings:
///   open                 ProjectRegistry.Record {opened: true}, as a terminal opened in the folder does
///   review…              ProjectRegistry.Review
///   dayPasses…           the test clock moves on ProjectOffer.TemporaryKeep, then a review
///   notice / read        the reason "unread notices" starts or stops naming the project
///   starts / ends        the reason "running terminals" starts or stops naming the folder
///   agentCheckout        ProjectRegistry.Record {opened: true} of a linked worktree under the home directory's .cache
///   storeFails / Back    that reason answers null, or answers again
/// Observed: whether the registry holds the project and offers it; what the reasons would answer; whether it has that worktree.
/// </summary>
sealed class ProjectOfferDriver : IScenarioDriver
{
    public const string Fixture = "a-project-in-a-temp-folder";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sw-project-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ProjectRegistry _registry;
    private readonly string _folder, _agentFolder;
    private bool _running;
    private string _key = "";
    private bool _notice, _unreadable;

    public ProjectOfferDriver()
    {
        var tmp = Directory.CreateDirectory(Path.Combine(_root, "tmp")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(tmp, "clone")).FullName;
        _agentFolder = Directory.CreateDirectory(Path.Combine(home, ".cache", "worktree")).FullName;
        var offer = new ProjectOffer(new FolderPlaces([tmp], home));
        offer.Reasons.Add(new OfferReason("running terminals", Folders: () => _running ? [_folder] : []));
        offer.Reasons.Add(new OfferReason("unread notices", Keys: () => _unreadable ? null : _notice ? [_key] : []));
        _registry = new ProjectRegistry(null, _time, home: home, offer: offer);
        _time.Advance(ProjectRegistry.SettleTime);
    }

    public Task<Reply?> StartAsync()
    {
        Open();
        return Task.FromResult(_key.Length > 0 ? null : Reply.Fault("the fixture's project was not recorded"));
    }

    private void Open() => _key = _registry.Record(_folder,
        new RepoIdentity(RepoIdentityStates.Repo, _folder, _folder, "main", false, null), opened: true) ?? "";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "open": Open(); break;
            case "reviewFree" or "reviewRunning" or "reviewHeld": _registry.Review(); break;
            case "dayPassesFree" or "dayPassesRunning" or "dayPassesAgents" or "dayPassesHeld" or "dayPassesUnsure":
                _time.Advance(ProjectOffer.TemporaryKeep);
                _registry.Review();
                break;
            case "notice": _notice = true; break;
            case "read": _notice = false; break;
            case "storeFails": _unreadable = true; break;
            case "storeBack": _unreadable = false; break;
            case "starts": _running = true; break;
            case "ends": _running = false; break;
            case "agentCheckout":
                _registry.Record(_agentFolder, new RepoIdentity(RepoIdentityStates.Repo, _agentFolder, _folder, "work", true), opened: true);
                break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        return Task.FromResult(Reply.Done());
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Entry" => Reply.Ok(_registry.Get(_key) is null ? "Gone"
            : _registry.ListOffered().Any(e => e.Key == _key) ? "Offered" : "Hidden"),
        "Hold" => Reply.Ok(!_notice ? "None" : _unreadable ? "CannotSay" : "Held"),
        "Run" => Reply.Ok(_running ? "Running" : "Idle"),
        "Checkout" => Reply.Ok(_registry.Get(_key)?.Checkouts.Count > 1 ? "Agents" : "Temp"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
