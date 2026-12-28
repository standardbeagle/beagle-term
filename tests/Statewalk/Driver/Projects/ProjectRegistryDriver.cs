using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Projects;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/project-registry-race.kdl: a real ProjectRegistry over its file with the daemon's rule (ProjectOffer), its handler
/// (ProjectRpcHandler) and a window that listens. The project's folder is in a temp directory of the driver's own and its time is up.
///
/// Bindings: pins = SetPinned, forgets = Forget, retires = Review, opens and opensAgain = Record {opened: true}, each parked at
/// <c>registry.saving</c>; pinSaved…, leavingSaved, forgottenSaved…, retiredSaved… and openingSaved… = the rest of that call, with
/// what the windows are told.
/// Observed: the registry, what a second registry reads from the file, and the last project.changed (with its pin) or project.removed
/// the window was sent.
/// </summary>
sealed class ProjectRegistryDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "one-project-in-three-hands";
    private const string Point = "registry.saving";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _path = Path.Combine(directory, "projects.db");
    private readonly Peer _window = new();
    private readonly Dictionary<string, Task> _calls = new(StringComparer.Ordinal);
    private ProjectRegistry _registry = null!;
    private string _home = "", _folder = "", _key = "", _leaving = "";

    public async Task<Reply?> StartAsync()
    {
        var tmp = Directory.CreateDirectory(Path.Combine(directory, "tmp")).FullName;
        _home = Directory.CreateDirectory(Path.Combine(directory, "home")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(tmp, "clone")).FullName;
        _registry = new ProjectRegistry(_path, _time, home: _home, offer: new ProjectOffer(new FolderPlaces([tmp], _home)));
        var handler = new ProjectRpcHandler(_registry);
        _key = Open() ?? "";

        // The list starts a review of its own; the time moves on only when that is through.
        var list = await Rpc.CallAsync(handler, _window, "project.list", new JsonObject { ["subscribe"] = true, ["window"] = true });
        if (Rpc.Refusal(list) is { } deaf) return deaf;
        await _registry.ReviewIfDue().WaitAsync(Bound);
        if (!list.GetProperty("result").GetProperty("projects").EnumerateArray().Any(p => p.GetProperty("key").GetString() == _key))
            return Reply.Fault("the window was not told of the project");
        _time.Advance(ProjectOffer.TemporaryKeep);
        foreach (var who in (string[])["pin", "leaving", "opening"]) _seams.Arm(who, Point);
        return null;
    }

    private string? Open() => _registry.Record(_folder, new RepoIdentity(RepoIdentityStates.Repo, _folder, _folder, "main", false, null), opened: true);

    public void Dispose() => _seams.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "pins": return await MakeAsync("pin", () => _registry.SetPinned(_key, true));
            case "forgets":
                _leaving = "Forgotten";
                return await MakeAsync("leaving", () => _registry.Forget(_key));
            case "retires":
                _leaving = "Retired";
                return await MakeAsync("leaving", _registry.Review);
            case "opens" or "opensAgain": return await MakeAsync("opening", () => Open());
            case "pinSaved" or "pinSavedGone" or "pinSavedAnew": return await SavedAsync("pin");
            case "leavingSaved" or "forgottenSavedBack" or "forgottenSavedBackPinned" or "retiredSavedBack" or "retiredSavedBackPinned":
                return await SavedAsync("leaving");
            case "openingSaved" or "openingSavedPinned" or "openingSavedGone": return await SavedAsync("opening");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> MakeAsync(string who, Action change)
    {
        _calls[who] = SeamControl.Start(who, () => { change(); return Task.CompletedTask; });
        return await _seams.UntilParkedAsync(who, Point) ? Reply.Done() : Reply.Fault($"the {who} never came to its save");
    }

    private async Task<Reply> SavedAsync(string who)
    {
        if (!_seams.Go(who)) return Reply.Fault($"the {who} was not on its way to its save");
        await _calls[who].WaitAsync(Bound);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Entry" => Standing(_registry),
        "File" => Standing(new ProjectRegistry(_path, _time, home: _home)),
        "Window" => Reply.Ok(LastHeard()),
        "Pin" or "Leaving" or "Opening" => Reply.Ok(!_calls.TryGetValue(instance, out var call) ? "Idle" : call.IsCompleted ? "Saved" : instance == "leaving" ? _leaving : "Made"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    /// <summary>Nothing said since the list: that had the project, without a pin.</summary>
    private string LastHeard()
    {
        var last = _window.Notices.LastOrDefault(n => n.GetProperty("method").GetString() is "project.changed" or "project.removed");
        if (last.ValueKind == JsonValueKind.Undefined) return "Shows";
        if (last.GetProperty("method").GetString() == "project.removed") return "ShowsNot";
        return last.GetProperty("params").GetProperty("project").GetProperty("pinned").GetBoolean() ? "ShowsPinned" : "Shows";
    }

    /// <summary>A registry that could not read its file is empty as well, and says nothing about the project.</summary>
    private Reply Standing(ProjectRegistry registry) => !registry.IsPersistent ? Reply.Fault("the registry could not read its file")
        : Reply.Ok(registry.Get(_key) is not { } entry ? "Gone" : entry.Pinned ? "Pinned" : "Held");
}
