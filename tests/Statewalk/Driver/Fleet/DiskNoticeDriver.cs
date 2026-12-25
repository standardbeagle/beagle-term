using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/disk-notice.kdl over the daemon's disk notices (FleetDiskNotices), on a test clock.
///
/// Bindings: the check looks every 30 s of test time at a disk of 100 GB; fills = 1 GB free for 4 min, spike = the same for a minute,
/// aLittleRoom = 6 GB (the bar is 5), roomAgain = 50 GB, silence = no reading for 10 min; upgradeWithRoom = a new FleetDiskNotices over the
/// questions the one before it left up; userReads = the window's answer (FleetDiskNotices.TryAnswer).
/// Observed: the questions up.
/// </summary>
sealed class DiskNoticeDriver : IScenarioDriver, IFleetDiskNoticesHost
{
    public const string Fixture = "runner-a-with-a-disk";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly List<OveruseQuestion> _open = [];
    private FleetDiskNotices _check;
    private long _freeGb = 50;
    private bool _silent;
    private bool _read;

    public DiskNoticeDriver() => _check = NewCheck();

    private FleetDiskNotices NewCheck() => new(this, HostHealthThresholds.Default, _time, startTimer: false);

    public void Dispose() => _check.Dispose();

    public Task<Reply?> StartAsync() => BeatAsync(TimeSpan.FromMinutes(1));

    private async Task<Reply?> BeatAsync(TimeSpan span)
    {
        for (var left = span; left > TimeSpan.Zero; left -= FleetDiskNotices.TickEvery)
        {
            _time.Advance(FleetDiskNotices.TickEvery);
            await _check.TickAsync(CancellationToken.None);
        }
        return null;
    }

    private async Task<Reply> DiskAsync(long freeGb, int minutes)
    {
        (_silent, _freeGb) = (false, freeGb);
        return await BeatAsync(TimeSpan.FromMinutes(minutes)) ?? Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "fills": return await DiskAsync(1, 4);
            case "spike":
                await DiskAsync(1, 1);
                return await DiskAsync(50, 1);
            case "aLittleRoom": return await DiskAsync(6, 4);
            case "roomAgain":
                _read = false;
                return await DiskAsync(50, 4);
            case "silence":
                _silent = true;
                return await BeatAsync(TimeSpan.FromMinutes(10)) ?? Reply.Done();
            case "upgradeWithRoom":
                _check.Dispose();
                _check = NewCheck();
                return await DiskAsync(50, 4);
            case "userReads":
                if (_open.LastOrDefault() is not { } q) return Reply.Fault("no notice is up");
                _read = true;
                return _check.TryAnswer(q.OwnerProcessId, q.Id, FleetDiskNotices.LeaveChoice) ? Reply.Done() : Reply.Fault("the answer was not taken");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(
        _open.Count switch { 0 => _read ? "Read" : "Quiet", 1 => _read ? "Told(after it was read)" : "Told", var n => $"Told({n} notices)" },
        new() { ["room"] = _freeGb switch { 1 => "none", 6 => "little", _ => "room" } }));

    public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() =>
        [("runner-a", _silent ? null : new FleetDiskReading("/", 100 * 1024, _freeGb * 1024))];
    public Task<IReadOnlyList<(string Folder, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string, long)>>([]);
    // A list, not a set: a second notice beside the first would show.
    public bool Ask(OveruseQuestion question) { _open.Add(question); return true; }
    public void Withdraw(string ownerProcessId, string questionId) => _open.RemoveAll(q => q.Id == questionId);
}
