using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What <see cref="FleetDiskNotices"/> needs of the daemon.</summary>
internal interface IFleetDiskNoticesHost
{
    /// <summary>Every machine of the fleet, with its disk as read now; null while the machine does not answer or its disk cannot be read.</summary>
    IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks();

    /// <summary>The largest folders in the place that is short, with their size (1K blocks, or files); empty when that is not known.</summary>
    Task<IReadOnlyList<(string Folder, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct);

    bool Ask(OveruseQuestion question);
    void Withdraw(string ownerProcessId, string questionId);
}

/// <summary>
/// Tells the user, once per machine, that a disk of the fleet is so full that work there will soon fail (docs/features/fleet-allocation.md,
/// "A disk that is almost full"): the level is <see cref="FleetDisk.Shortages"/>', on the aggregating daemon, which sees every machine.
/// The notice goes by itself once there is room to spare again (<see cref="RoomToSpare"/>, so a disk at the bar does not make it come
/// and go). A machine that does not answer says nothing about its disk: nothing is raised for it, and nothing taken down.
/// Nothing is ever deleted here. Model: tests/Statewalk/models/disk-notice.kdl.
/// </summary>
internal sealed class FleetDiskNotices : IDisposable
{
    internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(30);

    /// <summary>A disk is this long almost full before anything is said: longer than one reading is kept, so a file written and deleted again is no notice.</summary>
    internal static readonly TimeSpan StandsFor = TimeSpan.FromMinutes(3);

    /// <summary>There is room again when it would not be short with this part of what is free.</summary>
    internal const double RoomToSpare = 2.0 / 3;

    internal const string QuestionIdPrefix = "beagle-disk-";
    internal const string LeaveChoice = "leave";

    private readonly IFleetDiskNoticesHost _host;
    private readonly HostHealthThresholds _bars;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private readonly ITimer? _timer;
    private readonly Dictionary<string, Watch> _watches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One machine. Mutable only under <see cref="_gate"/>.</summary>
    private sealed class Watch
    {
        public DiskShortage? Short { get; set; }
        public DateTimeOffset Since { get; set; }
        public bool Up { get; set; }
        public bool Left { get; set; }
        public IReadOnlyList<(string Folder, long Size)>? Largest { get; set; }
        /// <summary>Whether a notice the daemon before this one left behind has been looked for: a live upgrade carries the cards on.</summary>
        public bool Cleared { get; set; }
    }

    public FleetDiskNotices(IFleetDiskNoticesHost host, HostHealthThresholds bars, TimeProvider? time = null, bool startTimer = true)
    {
        (_host, _bars, _time) = (host, bars, time ?? TimeProvider.System);
        if (startTimer) _timer = _time.CreateTimer(BeagleTerm.Utilities.CallbackGuard.ForTimer("disk notices", m => ServerLog.Log(m), () => _ = SafeTickAsync()), null, TickEvery, TickEvery);
    }

    private async Task SafeTickAsync()
    {
        try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.disk: tick failed: {ex.GetType().Name}"); }
    }

    /// <summary>The notice of a machine: always the same one, so there are never two, whichever daemon put it up.</summary>
    internal static string QuestionId(string machine) =>
        QuestionIdPrefix + new string(machine.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '-').ToArray());

    public async Task TickAsync(CancellationToken ct)
    {
        if (!await _ticking.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var disks = _host.Disks();
            var due = new List<(string Machine, DiskShortage Short, bool Known)>();
            var withdraw = new List<string>();
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                foreach (var gone in _watches.Keys.Where(m => !disks.Any(d => string.Equals(d.Machine, m, StringComparison.OrdinalIgnoreCase))).ToList())
                {
                    withdraw.Add(gone);
                    _watches.Remove(gone);
                }
                foreach (var (machine, disk) in disks)
                {
                    if (disk is null) continue;
                    if (!_watches.TryGetValue(machine, out var w)) _watches[machine] = w = new Watch();
                    var shortages = FleetDisk.Shortages(disk, _bars).ToList();
                    if (w.Short is { } was)
                    {
                        // What was said stays true until there is room to spare; only then does the next one, if any, count.
                        if (FleetDisk.Shortages(disk, _bars, RoomToSpare).FirstOrDefault(was.SameAs) is { } still) w.Short = still;
                        else
                        {
                            if (w.Up) withdraw.Add(machine);
                            (w.Short, w.Up, w.Left, w.Largest) = (null, false, false, null);
                        }
                    }
                    if (w.Short is null)
                    {
                        if (shortages.Count > 0) (w.Short, w.Since) = (shortages[0], now);
                        else if (!w.Cleared) { withdraw.Add(machine); w.Cleared = true; }
                    }
                    if (w is { Short: { } low, Up: false, Left: false } && now - w.Since >= StandsFor) due.Add((machine, low, w.Largest is not null));
                }
            }
            foreach (var machine in withdraw) _host.Withdraw(FleetOveruse.WindowOwner, QuestionId(machine));
            await Task.WhenAll(due.Select(d => TellAsync(d.Machine, d.Short, d.Known, ct))).ConfigureAwait(false);
        }
        finally { _ticking.Release(); }
    }

    private async Task TellAsync(string machine, DiskShortage low, bool known, CancellationToken ct)
    {
        if (!known)
        {
            IReadOnlyList<(string, long)> largest;
            try { largest = await _host.LargestAsync(machine, low, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { largest = []; }
            lock (_gate) if (_watches.TryGetValue(machine, out var w)) w.Largest = largest;
        }
        OveruseQuestion question;
        lock (_gate)
        {
            if (!_watches.TryGetValue(machine, out var w)) return;
            // Answerable before it is visible.
            w.Up = true;
            question = new OveruseQuestion(QuestionId(machine), FleetOveruse.WindowOwner, Title(machine, low), Text(low, w.Largest ?? []),
                [new OveruseChoice(LeaveChoice, "OK", "default")]);
        }
        if (_host.Ask(question)) { ServerLog.Log($"fleet.disk: told the user about {machine}"); return; }
        ServerLog.Log($"fleet.disk: could not tell the user about {machine} (surface refused)");
        lock (_gate) if (_watches.TryGetValue(machine, out var w)) w.Up = false;
    }

    /// <summary>The user has read or dismissed it: it does not come back before there was room again.</summary>
    public bool TryAnswer(string ownerProcessId, string questionId, string? choice)
    {
        if (ownerProcessId != FleetOveruse.WindowOwner || choice is not (null or LeaveChoice)) return false;
        lock (_gate)
        {
            if (_watches.FirstOrDefault(w => w.Value is { Short: not null, Left: false } && QuestionId(w.Key) == questionId).Value is not { } w) return false;
            (w.Up, w.Left) = (false, true);
        }
        _host.Withdraw(ownerProcessId, questionId);
        return true;
    }

    // ---- the words ---------------------------------------------------------------------------------

    /// <summary>A name read on another machine, as text: no line breaks, and nothing that would end the code marks it stands in.</summary>
    private static string Plain(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c) && c != '`').Take(120).ToArray());
        return clean.Length > 0 ? clean : "?";
    }

    internal static string Title(string machine, DiskShortage s) =>
        $"{machine}: almost no {(s.Files ? "room for new files" : "space left")} in {Plain(s.Mount)}";

    internal static string Text(DiskShortage s, IReadOnlyList<(string Folder, long Size)> largest)
    {
        var place = s.Temp ? "the temporary folder" : "the home folder";
        return "Work there will soon fail. "
            + (s.Files ? $"Less than {Math.Max(1, (int)Math.Floor(100.0 * s.Free / s.Total) + 1)}% of the files it can hold can still be created."
                : $"{Size(s.Free)} of {Size(s.Total)} left.")
            + (s.InMemory ? " This folder is kept in memory." : "") + "\n\n"
            + (largest.Count == 0 ? $"What uses the most in {place} is not known."
                : $"Uses the most in {place}: " + string.Join(", ", largest.Select(l =>
                    $"`{Plain(l.Folder)}` ({(s.Files ? l.Size.ToString(CultureInfo.InvariantCulture) + " files" : Size(l.Size / 1024))})")) + ".")
            + "\n\nWhat you can do: "
            + (s.Temp ? "delete what no running work needs in the temporary folder." : "delete old build results, caches or downloads there, the largest first.")
            + " This message goes away by itself when there is room again.";
    }

    private static string Size(long mb) => mb < 1024 ? $"{mb} MB" : $"{(mb / 1024.0).ToString(mb < 10 * 1024 ? "0.#" : "0", CultureInfo.InvariantCulture)} GB";

    public void Dispose() => _timer?.Dispose();
}

/// <summary><see cref="IFleetDiskNoticesHost"/> over the daemon's own polls and its questions to the user.</summary>
internal sealed class FleetDiskNoticesHost(FleetAllocations allocations, IFleetOveruseHost questions) : IFleetDiskNoticesHost
{
    public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() =>
        allocations.Pollers.Select(p => (p.Transport.Machine, p.Last is { State: "ok", Disk: { } disk } ? disk : null)).ToList();

    public async Task<IReadOnlyList<(string Folder, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct)
    {
        // A connection of its own: the machine's polls must not wait for it.
        if (allocations.Poller(machine)?.Transport.ShellFor(["-s", "--", shortage.Temp ? "temp" : "home", shortage.Files ? "files" : "space"]) is not { } cmd) return [];
        return FleetDisk.ParseLargest(await ProcChain.RunShAsync(cmd.File, cmd.Args, FleetDisk.LargestScript, FleetDisk.LargestTimeout, ct).ConfigureAwait(false));
    }

    public bool Ask(OveruseQuestion question) => questions.Ask(question);
    public void Withdraw(string ownerProcessId, string questionId) => questions.Withdraw(ownerProcessId, questionId);
}
