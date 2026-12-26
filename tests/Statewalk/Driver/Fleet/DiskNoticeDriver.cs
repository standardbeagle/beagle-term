using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/disk-notice.kdl over the daemon's disk notices (FleetDiskNotices), on a test clock.
///
/// Bindings: the check looks every 30 s of test time at a home and a temporary folder on 100 GB each, a new reading every time; fills = 1 GB
/// free at home for 4 min, tempFills = the same in the temporary folder, spike = the first for two minutes, with no question up meanwhile,
/// aLittleRoom = 6 GB (the bar is 5), roomAgain = 50 GB on both, silence = no reading for 10 min, tempUnread = readings of the home alone;
/// userReads = the window's answer (FleetDiskNotices.TryAnswer).
/// Observed: the questions up, and which folder the title names.
/// </summary>
sealed class DiskNoticeDriver : IScenarioDriver, IFleetDiskNoticesHost
{
    public const string Fixture = "runner-a-with-a-disk";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly List<OveruseQuestion> _open = [];
    private readonly FleetDiskNotices _check;
    private long _homeGb = 50, _tempGb = 50;
    private bool _silent, _tempUnread;
    private string? _read;

    public DiskNoticeDriver() => _check = new(this, HostHealthThresholds.Default, _time, startTimer: false);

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

    private async Task<Reply> DiskAsync(long homeGb, long tempGb, int minutes)
    {
        (_homeGb, _tempGb) = (homeGb, tempGb);
        return await BeatAsync(TimeSpan.FromMinutes(minutes)) ?? Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        (_silent, _tempUnread) = (false, false);
        switch (r.Action)
        {
            case "fills": return await DiskAsync(1, _tempGb, 4);
            case "tempFills": return await DiskAsync(_homeGb, 1, 4);
            case "spike":
                await DiskAsync(1, 50, 2);
                if (_open.Count > 0) return Reply.Fault("a notice after two minutes");
                return await DiskAsync(50, 50, 1);
            case "aLittleRoom": return await DiskAsync(6, _tempGb, 4);
            case "roomAgain":
                _read = null;
                return await DiskAsync(50, 50, 4);
            case "silence":
                _silent = true;
                return await BeatAsync(TimeSpan.FromMinutes(10)) ?? Reply.Done();
            case "tempUnread":
                _tempUnread = true;
                return await BeatAsync(TimeSpan.FromMinutes(4)) ?? Reply.Done();
            case "userReads":
                if (_open.LastOrDefault() is not { } q) return Reply.Fault("no notice is up");
                _read = About(q) == "Told" ? "Read" : "ReadTemp";
                return _check.TryAnswer(q.OwnerProcessId, q.Id, FleetDiskNotices.LeaveChoice) ? Reply.Done() : Reply.Fault("the answer was not taken");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(
        _open.Count switch { 0 => _read ?? "Quiet", 1 => About(_open[0]), var n => $"Told({n} notices)" },
        new() { ["room"] = _homeGb switch { 1 => "none", 6 => "little", _ => "room" }, ["temp"] = _tempGb == 1 ? "none" : "room" }));

    private static string About(OveruseQuestion q) =>
        q.Title.EndsWith(" in /", StringComparison.Ordinal) ? "Told" : q.Title.EndsWith(" in /tmp", StringComparison.Ordinal) ? "ToldTemp" : $"Told({q.Title})";

    public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() =>
        [("runner-a", _silent ? null : new FleetDiskReading("/", 100 * 1024, _homeGb * 1024,
            Temp: _tempUnread ? null : new FleetDiskReading("/tmp", 100 * 1024, _tempGb * 1024), TempRead: !_tempUnread))];
    public Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string, long)>>([]);
    // As the daemon's store does (SurfaceStore.Put): the same id replaces what is up. Under another id it stands beside it, and shows as a second notice.
    public bool Ask(OveruseQuestion question)
    {
        _open.RemoveAll(q => q.OwnerProcessId == question.OwnerProcessId && q.Id == question.Id);
        _open.Add(question);
        return true;
    }
    public void Withdraw(string ownerProcessId, string questionId) => _open.RemoveAll(q => q.Id == questionId);
    // With a fixer: DiskFixerDriver.
    public (FleetFixer? Fixer, string? Problem) Fixer() => (null, null);
    public Task<int>? StartFixer(FleetFixer fixer, string finding) => null;
}
