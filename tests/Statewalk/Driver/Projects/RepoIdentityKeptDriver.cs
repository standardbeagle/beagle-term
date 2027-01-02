using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/repo-identity-kept.kdl: a real <see cref="RepoIdentityCache"/> over a folder in the scenario's own directory.
///
/// Bindings: init, switch and remove write the files git would, and move the folder away; every ask is
/// <see cref="RepoIdentityCache.GetCurrent"/>; aMinutePasses is the cache's clock, which stands an hour ahead so that what is written
/// here is not new to it. Observed: the folder on the disk, what the last ask said, and whether it read the repository.
/// </summary>
sealed class RepoIdentityKeptDriver : IScenarioDriver
{
    public const string Fixture = "a-folder-whose-repository-is-kept";

    private readonly string _folder;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(1));
    private readonly RepoIdentityCache _cache;
    private RepoIdentity? _said;
    private int _reads, _readsBefore;
    private bool _changed;

    public RepoIdentityKeptDriver(string directory)
    {
        _folder = Path.Combine(directory, "app");
        Directory.CreateDirectory(_folder);
        _cache = new RepoIdentityCache(_time) { Observed = (_, _) => _reads++ };
    }

    private string Head => Path.Combine(_folder, ".git", "HEAD");

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_folder)!, recursive: true);

    public Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "init":
                Directory.CreateDirectory(Path.GetDirectoryName(Head)!);
                File.WriteAllText(Head, "ref: refs/heads/main\n");
                _changed = true;
                break;
            case "switch":
                File.WriteAllText(Head, "ref: refs/heads/topic\n");
                _changed = true;
                break;
            case "remove":
                Directory.Move(_folder, _folder + "-moved");
                _changed = true;
                break;
            case "aMinutePasses":
                _time.Advance(RepoIdentityCache.Ttl);
                _changed = true;
                break;
            case "askPlain" or "askOnMain" or "askOnTopic" or "askGone" or "askAgain":
                _readsBefore = _reads;
                _said = _cache.GetCurrent(_folder);
                _changed = false;
                break;
            default:
                return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        return Task.FromResult(Reply.Done());
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Folder" => Reply.Ok(!Directory.Exists(_folder) ? "Gone" : !File.Exists(Head) ? "Plain" : File.ReadAllText(Head).Contains("topic") ? "OnTopic" : "OnMain"),
        "Ask" => Reply.Ok(_said is null || _changed ? "Open" : "Answered"),
        "Look" => Reply.Ok(_said is null || _reads > _readsBefore ? "Read" : "Kept"),
        "Said" => Reply.Ok(_said switch
        {
            null => "Nothing",
            { State: RepoIdentityStates.None } => "NoRepository",
            { Branch: "main" } => "Main",
            { Branch: "topic" } => "Topic",
            _ => "Other",
        }),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
