using System.Text.Json;
using BeagleTerm.SessionServer.Fleet;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/file-stage-race.kdl: the donor and the adopter are two processes (<see cref="SecondProcess"/>), since a stage is named for
/// its process. Each saves both files that are staged by FleetFiles.StagePath, the leases (FleetLeaseFile.Save) and the run
/// history (FleetRunHistoryFile.Save), in step with each other.
///
/// Bindings: …Opens = the saves until their stages are open (<c>fleet.file.stage-open</c>); …Finishes = until these are written and
/// flushed (<c>fleet.file.staged</c>); …Renames, …RenamesPartial = the saves end.
/// Observed: each writer's own account of where its saves are; each stage, by the name its writer gives it, and each file, as
/// they are on disk. A state is told only where the leases and the run history agree on it.
/// </summary>
sealed class FileStageRaceDriver : IScenarioDriver
{
    public const string Fixture = "two-daemons-one-fleet-file";
    public const string Writer = "fleet-file-writer";
    private const string Open = "fleet.file.stage-open", Staged = "fleet.file.staged";

    private readonly string _root;
    private readonly Dictionary<string, SecondProcess> _daemons;
    private readonly Dictionary<string, string[]> _stages = [];
    private readonly Dictionary<string, string> _state = new() { ["d"] = "Idle", ["a"] = "Idle" };

    public FileStageRaceDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        if (!new FleetLeaseFile(Files[0]).Save(Leases("before")) || !new FleetRunHistoryFile(Files[1]).Save(Hours("before")))
            throw new IOException("the files there are before could not be written");
        _daemons = new() { ["d"] = new(Writer, Files[0], Files[1]), ["a"] = new(Writer, Files[0], Files[1]) };
    }

    private string[] Files => [Path.Combine(_root, "fleet-leases.json"), Path.Combine(_root, "fleet-runs.json")];

    private static FleetLeaseRecord[] Leases(string by) =>
        [new("lease-1", "here", "p-1", by, "box", null, "active", "box", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null)];

    private static FleetRunHour[] Hours(string by) => [new() { Machine = by, Host = by, Hour = 1, Runs = 1 }];

    public async Task<Reply?> StartAsync()
    {
        foreach (var (who, daemon) in _daemons) _stages[who] = (await daemon.AskAsync("stages")).Split('|');
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        if (r.Action![1..] is not ("Opens" or "Finishes" or "Renames" or "RenamesPartial")) return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        _state[r.Instance!] = await _daemons[r.Instance!].AskAsync(r.Action[1..]);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Stage" => Both(_stages[instance[^1..]].Select(s => !File.Exists(s) ? "Empty" : IsWhole(s) ? "Whole" : "Partial")),
        "File" => Both(Files.Select(f => IsWhole(f) ? "Good" : "Torn")),
        _ => _state[instance],
    }));

    private static string Both(IEnumerable<string> states) => string.Join(" and ", states.Distinct());

    /// <summary>One lease or one hour, to the end of the text. A stage that is being written is locked by its writer.</summary>
    private static bool IsWhole(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.EnumerateObject().Any(p => p.Value is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() == 1);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return false; }
    }

    public void Dispose()
    {
        foreach (var daemon in _daemons.Values) daemon.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>One daemon's process. It answers with the state its two saves are in, in the model's words.</summary>
    public static Func<string, Task<string>> Write(string leases, string history)
    {
        var seams = new SeamControl();
        string[] saves = ["leases", "history"];
        foreach (var save in saves) seams.Arm(save, Open, Staged);
        Task<bool>[] running = [];
        return async line =>
        {
            if (line == "stages") return FleetFiles.StagePath(leases) + "|" + FleetFiles.StagePath(history);
            if (line == "Opens")
                running = [As(saves[0], () => new FleetLeaseFile(leases).Save(Leases("p-" + Environment.ProcessId))),
                    As(saves[1], () => new FleetRunHistoryFile(history).Save(Hours("m-" + Environment.ProcessId)))];
            else
                foreach (var save in saves) seams.Go(save);
            for (var i = 0; i < running.Length; i++) await seams.ParkedOrEndedAsync(saves[i], running[i]);
            return Both(running.Select((save, i) => seams.ParkedAt(saves[i]) switch
            {
                Open => "Writing",
                Staged => "Staged",
                _ => save.IsCompletedSuccessfully && save.Result ? "Done" : "NotSaved",
            }));
        };

        static Task<bool> As(string actor, Func<bool> save) => Task.Run(() =>
        {
            SeamControl.Actor = actor;
            return save();
        });
    }
}
