using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer.SmartCd;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/smart-cd-record-handover.kdl against the donor's real FrecencyStore, and an adopter that is a process of its own
/// (this program in <see cref="AdopterMode"/>), because each daemon names its stage after its process.
///
/// Bindings:
///   noteVisit, noteVisitFrozen   FrecencyStore.Add of a directory not visited before
///   stage, skip                  the queued save goes on from its pause point (smart-cd.save-queued)
///   putInPlace, giveUp           the staged save goes on (StagedForTests)
///   freeze, thaw                 FrecencyStore.Freeze and Thaw, as SessionServer.LiveUpgrade.cs calls them; Freeze waits for no save here
///   letGo                        nothing: the donor stays frozen, and its saves may still land
///   take                         the adopter process reads the file, adds a visit and saves
///   failBefore, failAfter        the adopter process is killed
/// Observed: where the donor's saves are held; with none under way, whether every visit it noted is in the file; and whether the
/// file has the adopter's visit while the adopter lives. Donor and Adopter are what the driver last did to them.
/// </summary>
sealed class SmartCdHandoverDriver : IScenarioDriver
{
    public const string Fixture = "a-donor-and-its-smart-cd-record";
    public const string AdopterMode = "smart-cd-adopter";
    private const string Queued = "smart-cd.save-queued", Saves = "donor-save", AdoptersVisit = "/adopter";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _root;
    private readonly SeamControl _seams = new();
    private readonly List<string> _visits = [];
    private readonly FrecencyStore _donor;
    private volatile ManualResetEventSlim? _staged;
    private Process? _adopter;
    private string _donorIs = "Serving", _adopterIs = "Waiting";

    public SmartCdHandoverDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _donor = new FrecencyStore(Record) { StagedForTests = HoldStaged };
    }

    private string Record => Path.Combine(_root, "smart-cd.json");
    private string Stage => $"{Record}.{Environment.ProcessId}.tmp";

    public Task<Reply?> StartAsync()
    {
        // The record there is before the upgrade; its save is not held, since no actor makes it.
        _donor.StagedForTests = null;
        Note();
        if (!_donor.Flush(Bound)) return Task.FromResult<Reply?>(Reply.Fault("the first record was not saved"));
        _donor.StagedForTests = HoldStaged;
        _seams.Arm(Saves, Queued);
        SeamControl.Actor = Saves;
        return Task.FromResult<Reply?>(null);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        // The queued save runs under the name of whoever queued it.
        SeamControl.Actor = Saves;
        switch (r.Action)
        {
            case "noteVisit":
                Note();
                await _seams.UntilParkedAsync(Saves, Queued);
                return Reply.Done();
            case "noteVisitFrozen":
                Note();
                // A save it should not have queued is seen only once it is at its pause point.
                await SettledAsync(() => _seams.ParkedAt(Saves) == Queued || _donor.Flush(TimeSpan.Zero));
                return Reply.Done();
            case "stage" or "skip":
                if (!_seams.Go(Saves)) return Reply.Fault("no save is queued");
                await SettledAsync(() => _staged is not null || _donor.Flush(TimeSpan.Zero));
                return Reply.Done();
            case "putInPlace" or "giveUp":
                if (_staged is not { } held) return Reply.Fault("no save is staged");
                _staged = null;
                held.Set();
                await SettledAsync(() => !File.Exists(Stage));
                return Reply.Done();
            case "freeze":
                _donor.Freeze(TimeSpan.Zero);
                _donorIs = "Frozen";
                return Reply.Done();
            case "letGo":
                _donorIs = "HandedOver";
                return Reply.Done();
            case "thaw":
                _donor.Thaw();
                _donorIs = "Stays";
                await _seams.UntilParkedAsync(Saves, Queued);
                return Reply.Done();
            case "take":
                await StartAdopterAsync();
                await _adopter!.StandardInput.WriteLineAsync("take");
                if (await SaidAsync() != "keeps") return Reply.Fault("the adopter did not save its record");
                _adopterIs = "Keeps";
                return Reply.Done();
            case "failBefore":
                await StartAdopterAsync();
                KillAdopter();
                return Reply.Done();
            case "failAfter":
                KillAdopter();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "File" => _adopterIs != "Keeps" ? "Donors" : InFile().Contains(AdoptersVisit) ? "Successors" : "Overwritten",
        "Save" => (_staged is not null || File.Exists(Stage), _seams.ParkedAt(Saves) == Queued) switch
        {
            (true, true) => "StagedAndQueued",
            (true, false) => "Staged",
            (false, true) => "Queued",
            _ => _visits.All(InFile().Contains) ? "Saved" : "Owed",
        },
        "Donor" => _donorIs,
        "Adopter" => _adopterIs,
        _ => $"no observation for {machine}",
    }));

    private void Note()
    {
        _visits.Add($"/visit/{_visits.Count + 1}");
        _donor.Add(_visits[^1]);
    }

    private void HoldStaged()
    {
        var go = new ManualResetEventSlim(false);
        _staged = go;
        _seams.Hold(go, "a staged save");
    }

    private HashSet<string> InFile()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Record));
        return [.. doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("path").GetString()!)];
    }

    /// <summary>Waits for what the store should do, and no longer than the bound: what it did instead is for the observation to say.</summary>
    private static async Task SettledAsync(Func<bool> holds)
    {
        for (var until = DateTime.UtcNow + Bound; !holds() && DateTime.UtcNow < until;) await Task.Delay(1);
    }

    // ---- the adopter ----

    private async Task StartAdopterAsync()
    {
        _adopter = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [typeof(SmartCdHandoverDriver).Assembly.Location, AdopterMode, Record])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        if (await SaidAsync() != "waits") throw new InvalidOperationException("the adopter did not start");
    }

    private async Task<string?> SaidAsync() => await _adopter!.StandardOutput.ReadLineAsync().WaitAsync(Bound);

    private void KillAdopter()
    {
        _adopter!.Kill();
        _adopter.WaitForExit();
        _adopterIs = "Gone";
    }

    /// <summary>The adopter's process: it takes the record when told to, and lives until its input ends.</summary>
    public static int RunAdopter(string record)
    {
        Console.WriteLine("waits");
        FrecencyStore? store = null;
        while (Console.ReadLine() is { } line)
        {
            if (line != "take") return 1;
            store = new FrecencyStore(record);
            store.Add(AdoptersVisit);
            Console.WriteLine(store.Flush(Bound) ? "keeps" : "could not save");
        }
        return 0;
    }

    public void Dispose()
    {
        SeamControl.Actor = null;
        _donor.StagedForTests = null; // before the queued save goes on, or it would be held again
        _seams.Dispose();
        _staged?.Set();
        _donor.Flush(Bound);
        if (_adopter is { } adopter)
        {
            if (!adopter.HasExited) adopter.Kill();
            adopter.Dispose();
        }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
