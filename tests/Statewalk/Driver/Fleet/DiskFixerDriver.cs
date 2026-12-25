using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/disk-fixer.kdl over the daemon's disk notices with a fixer set (FleetDiskNotices, FleetFixer), on a test clock.
///
/// Bindings: the check looks every 30 s of test time at a home on 100 GB, a new reading every time; the fills actions = 1 GB free for
/// 4 min, roomAgain = 50 GB for 4 min, and fixerMakesRoom the same after the fixer's call has ended with 0; fixerEnds, fixerFails, endsLate =
/// the open call ends with 0, 1, 1; timeIsUp = 31 min, silentPastItsTime = no reading for 40 min and one minute of readings after it;
/// userReads = the window's answer (FleetDiskNotices.TryAnswer).
/// Observed: the questions up, and the calls of the fixer that have not ended.
/// </summary>
sealed class DiskFixerDriver : IScenarioDriver, IFleetDiskNoticesHost
{
    public const string Fixture = "runner-a-with-a-fixer";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly List<OveruseQuestion> _open = [];
    private readonly List<TaskCompletionSource<int>> _calls = [];
    private readonly FleetDiskNotices _check;
    private long _freeGb = 50;
    private bool _silent, _cannotStart, _over, _read;

    public DiskFixerDriver() => _check = new(this, HostHealthThresholds.Default, _time, startTimer: false);

    public void Dispose() => _check.Dispose();

    public Task<Reply?> StartAsync() => BeatAsync(1);

    private async Task<Reply?> BeatAsync(int minutes)
    {
        for (var left = TimeSpan.FromMinutes(minutes); left > TimeSpan.Zero; left -= FleetDiskNotices.TickEvery)
        {
            _time.Advance(FleetDiskNotices.TickEvery);
            await _check.TickAsync(CancellationToken.None);
        }
        return null;
    }

    private async Task<Reply> AfterAsync(int minutes) => await BeatAsync(minutes) ?? Reply.Done();

    private IEnumerable<TaskCompletionSource<int>> Working => _calls.Where(c => !c.Task.IsCompleted);

    private async Task<Reply> EndsAsync(int code, int minutes)
    {
        if (Working.ToList() is not [var call]) return Reply.Fault("the fixer does not run once");
        call.SetResult(code);
        return await AfterAsync(minutes);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        (_silent, _cannotStart) = (false, r.Action == "fillsAndItCannotStart");
        switch (r.Action)
        {
            case "fills":
                (_freeGb, _over) = (1, false);
                return await AfterAsync(4);
            case "fillsAgainWhileItWorks" or "fillsAndItCannotStart":
                _freeGb = 1;
                return await AfterAsync(4);
            case "fixerMakesRoom":
                _freeGb = 50;
                return await EndsAsync(0, 4);
            case "fixerEnds": return await EndsAsync(0, 1);
            case "fixerFails" or "endsLate": return await EndsAsync(1, 1);
            case "timeIsUp":
                _over = true;
                return await AfterAsync(31);
            case "silentPastItsTime":
                (_silent, _over) = (true, true);
                await BeatAsync(40);
                if (_open.Count > 0) return Reply.Fault("a notice about a machine that does not answer");
                _silent = false;
                return await AfterAsync(1);
            case "staysShort": return await AfterAsync(40);
            case "roomAgain":
                (_freeGb, _read) = (50, false);
                return await AfterAsync(4);
            case "userReads":
                if (_open.LastOrDefault() is not { } q) return Reply.Fault("no notice is up");
                _read = true;
                return _check.TryAnswer(q.OwnerProcessId, q.Id, FleetDiskNotices.LeaveChoice) ? Reply.Done() : Reply.Fault("the answer was not taken");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>With no notice up, what the user knows and what the fixer does tell the states apart: short, and nobody told, is the fixer's.</summary>
    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var working = Working.Count();
        var state = _open.Count switch
        {
            1 => "Told",
            > 1 => $"Told({_open.Count} notices)",
            _ when _read => "Read",
            _ when _freeGb == 50 => "Quiet",
            _ => working > 0 ? "WithFixer" : "FixerDone",
        };
        return Task.FromResult(Reply.Ok(state, new()
        {
            ["room"] = _freeGb == 50 ? "room" : "none",
            ["program"] = working switch { 0 => "idle", 1 => "working", _ => "two" },
            ["time"] = _over ? "over" : "left",
        }));
    }

    public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() =>
        [("runner-a", _silent ? null : new FleetDiskReading("/", 100 * 1024, _freeGb * 1024, TempRead: true))];
    public Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string, long)>>([]);
    public (FleetFixer? Fixer, string? Problem) Fixer() => (new FleetFixer("make-room", [], TimeSpan.FromMinutes(30)), null);
    public Task<int>? StartFixer(FleetFixer fixer, string finding)
    {
        if (_cannotStart) return null;
        _calls.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
        return _calls[^1].Task;
    }
    // As the daemon's store does (SurfaceStore.Put): the same id replaces what is up.
    public bool Ask(OveruseQuestion question)
    {
        _open.RemoveAll(q => q.OwnerProcessId == question.OwnerProcessId && q.Id == question.Id);
        _open.Add(question);
        return true;
    }
    public void Withdraw(string ownerProcessId, string questionId) => _open.RemoveAll(q => q.Id == questionId);
}
