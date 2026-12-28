using BeagleTerm.Formatting;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What <see cref="FleetDiskNotices"/> needs of the daemon.</summary>
internal interface IFleetDiskNoticesHost
{
    /// <summary>Every machine of the fleet, with its disk as read now; null while the machine does not answer or its disk cannot be read.</summary>
    IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks();

    /// <summary>The largest files and folders in the place that is short, with their size (1K blocks, or files); empty when that is not known.</summary>
    Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct);

    bool Ask(OveruseQuestion question);
    void Withdraw(string ownerProcessId, string questionId);

    /// <summary>The user's fixer as set now, or what is wrong with the setting; neither when none is set.</summary>
    (FleetFixer? Fixer, string? Problem) Fixer();
    /// <summary>Starts the fixer; the task ends with its exit code. Null when it could not be started.</summary>
    Task<int>? StartFixer(FleetFixer fixer, string finding);
}

/// <summary>
/// Tells the user that a disk of the fleet is so full that work there will soon fail (docs/features/fleet-allocation.md, "A disk that is
/// almost full"): one notice per machine, about everything that is short there (<see cref="FleetDisk.Shortages"/>), on the aggregating
/// daemon, which sees every machine. What it says goes by itself once there is room to spare again (<see cref="RoomToSpare"/>, so a disk at
/// the bar does not make it come and go). A machine that does not answer, and a part that could not be read, say nothing: nothing new is
/// found there, and nothing taken down; what was found before is still said. What the user has read stays unsaid until there was room
/// again; something else that runs short is said. Nothing is ever deleted here. Model: tests/Statewalk/models/disk-notice.kdl.
/// <para>
/// A fixer the user has set (<see cref="FleetFixer"/>) is told first, once for each thing that runs short, and the user only when that is
/// still short after the fixer's time. Whatever keeps the fixer from helping (it cannot be started, it fails, an earlier call still works)
/// means that the user is told at once, and a machine that falls silent meanwhile does not keep the notice back: a fixer may delay a
/// notice, never swallow it. Model: tests/Statewalk/models/disk-fixer.kdl.
/// </para>
/// </summary>
internal sealed class FleetDiskNotices : IDisposable
{
    internal static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A disk is this long almost full before anything is said, and in two readings at least (one is kept for minutes, and over a computer's
    /// sleep): a file written and deleted again is no notice.
    /// </summary>
    internal static readonly TimeSpan StandsFor = TimeSpan.FromMinutes(3);

    /// <summary>There is room again when it would not be short with this part of what is free.</summary>
    internal const double RoomToSpare = 2.0 / 3;

    internal const string QuestionIdPrefix = "beagle-disk-";
    internal const string LeaveChoice = "leave";

    private readonly IFleetDiskNoticesHost _host;
    private readonly HostHealthThresholds? _given;
    private HostHealthThresholds Bars => _given ?? Settings.ServerSettings.Current.Health;
    private readonly TimeProvider _time;
    private readonly Func<ViewerFormats> _formats;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ticking = new(1, 1);
    private readonly ITimer? _timer;
    private readonly Dictionary<string, Watch> _watches = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The last call of the fixer for each machine: there is never a second one beside it. Only under <see cref="_gate"/>.</summary>
    private readonly Dictionary<string, Task<int>> _fixing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Something a machine runs short of. Mutable only under <see cref="_gate"/>.</summary>
    private sealed class Low(DiskShortage what, DateTimeOffset since, FleetDiskReading first)
    {
        public DiskShortage What { get; set; } = what;
        public DateTimeOffset Since { get; } = since;
        public FleetDiskReading First { get; } = first;
        /// <summary>A second reading said so too.</summary>
        public bool Again { get; set; }
        /// <summary>The user has read it.</summary>
        public bool Left { get; set; }
        public IReadOnlyList<(string Path, long Size)>? Largest { get; set; }
        /// <summary>The fixer was told, or there is none that could be.</summary>
        public bool Offered { get; set; }
        public FixerCall? Fixer { get; set; }
        /// <summary>Why the fixer that is set was not told.</summary>
        public string? FixerProblem { get; set; }

        public bool Stands(DateTimeOffset now) => Again && now - Since >= StandsFor;
    }

    /// <summary>One call of the fixer: it has until <paramref name="Until"/>, unless it fails before.</summary>
    private sealed record FixerCall(FleetFixer Fixer, DateTimeOffset Until, Task<int> Run)
    {
        private bool Failed => Run.IsCompleted && !(Run.IsCompletedSuccessfully && Run.Result == 0);
        public bool HasTime(DateTimeOffset now) => now < Until && !Failed;

        public string Outcome(ViewerFormats formats) =>
            !Run.IsCompleted ? $"has had {formats.Number((long)Fixer.Time.TotalMinutes)} minutes and is still running."
            : !Failed ? "has ended, and there is still not enough room."
            : Run.IsCompletedSuccessfully ? $"failed (exit code {Run.Result})." : "failed.";
    }

    /// <summary>One machine. Mutable only under <see cref="_gate"/>.</summary>
    private sealed class Watch
    {
        public List<Low> Lows { get; } = [];
        /// <summary>What the notice that is up says; empty when none is.</summary>
        public IReadOnlyList<Low> Said { get; set; } = [];

        /// <summary>What the notice should say now, the home and room for data first.</summary>
        public IReadOnlyList<Low> ToSay(DateTimeOffset now) =>
            InOrder(Lows.Where(l => l is { Left: false, Offered: true } && l.Stands(now) && l.Fixer?.HasTime(now) != true));

        /// <summary>What the fixer has not been told of yet.</summary>
        public IReadOnlyList<Low> ToOffer(DateTimeOffset now) => InOrder(Lows.Where(l => !l.Offered && l.Stands(now)));

        private static List<Low> InOrder(IEnumerable<Low> lows) => lows.OrderBy(l => l.What.Temp).ThenBy(l => l.What.Files).ToList();
    }

    /// <param name="bars">Null: as this host is set.</param>
    public FleetDiskNotices(IFleetDiskNoticesHost host, HostHealthThresholds? bars, TimeProvider? time = null, bool startTimer = true, Func<ViewerFormats>? formats = null)
    {
        (_host, _given, _time, _formats) = (host, bars, time ?? TimeProvider.System, formats ?? (() => ViewerFormatsBook.Here));
        if (startTimer) _timer = _time.CreateTimer(BeagleTerm.Utilities.CallbackGuard.ForTimer("disk notices", m => ServerLog.Log(m), () => _ = SafeTickAsync()), null, TickEvery, TickEvery);
    }

    private async Task SafeTickAsync()
    {
        try { await TickAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"fleet.disk: tick failed: {ex.GetType().Name}"); }
    }

    /// <summary>The notice of a machine: always the same one, so there are never two.</summary>
    internal static string QuestionId(string machine) =>
        QuestionIdPrefix + new string(machine.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '-').ToArray());

    public async Task TickAsync(CancellationToken ct)
    {
        if (!await _ticking.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var disks = _host.Disks();
            var offer = new List<(string Machine, IReadOnlyList<Low> Lows)>();
            var due = new List<(string Machine, Low Lead)>();
            var withdraw = new List<string>();
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                foreach (var gone in _watches.Keys.Where(m => !disks.Any(d => string.Equals(d.Machine, m, StringComparison.OrdinalIgnoreCase))).ToList())
                {
                    if (_watches[gone].Said.Count > 0) withdraw.Add(gone);
                    _watches.Remove(gone);
                }
                foreach (var (machine, disk) in disks)
                {
                    if (disk is null) continue;
                    if (!_watches.TryGetValue(machine, out var w)) _watches[machine] = w = new Watch();
                    Take(w, disk, now);
                    if (w.ToOffer(now) is { Count: > 0 } lows) offer.Add((machine, lows));
                }
            }
            await Task.WhenAll(offer.Select(o => OfferAsync(o.Machine, o.Lows, ct))).ConfigureAwait(false);
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                // A machine that is silent too: what the fixer had its time for was found before, and is said now.
                foreach (var (machine, _) in disks)
                {
                    if (!_watches.TryGetValue(machine, out var w)) continue;
                    var say = w.ToSay(now);
                    if (say.SequenceEqual(w.Said)) continue;
                    if (say.Count > 0) due.Add((machine, say[0]));
                    else
                    {
                        withdraw.Add(machine);
                        w.Said = [];
                    }
                }
            }
            foreach (var machine in withdraw) _host.Withdraw(FleetOveruse.WindowOwner, QuestionId(machine));
            await Task.WhenAll(due.Select(d => TellAsync(d.Machine, d.Lead, ct))).ConfigureAwait(false);
        }
        finally { _ticking.Release(); }
    }

    /// <summary>What a reading changes: what is short stays so until there is room to spare, or for as long as the reading does not tell.</summary>
    private void Take(Watch w, FleetDiskReading disk, DateTimeOffset now)
    {
        var spare = FleetDisk.Shortages(disk, Bars, RoomToSpare).ToList();
        foreach (var low in w.Lows.Where(l => FleetDisk.Tells(disk, l.What)).ToList())
        {
            if (spare.FirstOrDefault(low.What.SameAs) is not { } still) { w.Lows.Remove(low); continue; }
            low.What = still;
            low.Again |= !ReferenceEquals(disk, low.First);
        }
        w.Lows.AddRange(FleetDisk.Shortages(disk, Bars).Where(s => !w.Lows.Any(l => s.SameAs(l.What))).Select(s => new Low(s, now, disk)).ToList());
    }

    /// <summary>Tells the fixer, where one is set and free. After it the user is told, or the fixer has its time.</summary>
    private async Task OfferAsync(string machine, IReadOnlyList<Low> lows, CancellationToken ct)
    {
        FixerCall? call = null;
        string? problem = null;
        try
        {
            (var fixer, problem) = _host.Fixer();
            bool busy;
            lock (_gate) busy = _fixing.TryGetValue(machine, out var before) && !before.IsCompleted;
            if (fixer is not null && !busy)
            {
                var largest = await LargestAsync(machine, lows[0].What, ct).ConfigureAwait(false);
                if (_host.StartFixer(fixer, fixer.Finding(machine, lows.Select(l => l.What).ToList(), largest)) is { } run)
                    call = new FixerCall(fixer, _time.GetUtcNow() + fixer.Time, run);
                else problem = "its command could not be started";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { problem = ex.GetType().Name; }
        if (call is not null) ServerLog.Log($"fleet.disk: told the fixer about {machine}");
        else if (problem is not null) ServerLog.Log($"fleet.disk: the fixer was not told about {machine}: {problem}");
        lock (_gate)
        {
            if (call is not null) _fixing[machine] = call.Run;
            foreach (var low in lows) (low.Offered, low.Fixer, low.FixerProblem) = (true, call, problem);
        }
    }

    private async Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct)
    {
        try { return await _host.LargestAsync(machine, shortage, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return []; }
    }

    private async Task TellAsync(string machine, Low lead, CancellationToken ct)
    {
        if (lead.Largest is null)
        {
            var largest = await LargestAsync(machine, lead.What, ct).ConfigureAwait(false);
            lock (_gate) lead.Largest = largest;
        }
        OveruseQuestion question;
        IReadOnlyList<Low> before;
        lock (_gate)
        {
            // The user may have read the notice that was up while the folders were read.
            if (!_watches.TryGetValue(machine, out var w) || w.ToSay(_time.GetUtcNow()) is not { Count: > 0 } say || say[0].Largest is null) return;
            before = w.Said;
            // Answerable before it is visible.
            w.Said = say;
            question = new OveruseQuestion(QuestionId(machine), FleetOveruse.WindowOwner, Title(machine, say[0].What),
                Text(say.Select(l => l.What).ToList(), say[0].Largest ?? [], _formats(), OfFixer(say, _formats())), [new OveruseChoice(LeaveChoice, "OK", "default")]);
        }
        if (_host.Ask(question)) { ServerLog.Log($"fleet.disk: told the user about {machine}"); return; }
        ServerLog.Log($"fleet.disk: could not tell the user about {machine} (surface refused)");
        lock (_gate) if (_watches.TryGetValue(machine, out var w)) w.Said = before;
    }

    /// <summary>The user has read or dismissed it: what it said is not said again before there was room again.</summary>
    public bool TryAnswer(string ownerProcessId, string questionId, string? choice)
    {
        if (ownerProcessId != FleetOveruse.WindowOwner || choice is not (null or LeaveChoice)) return false;
        lock (_gate)
        {
            if (_watches.FirstOrDefault(w => w.Value.Said.Count > 0 && QuestionId(w.Key) == questionId).Value is not { } w) return false;
            foreach (var low in w.Said) low.Left = true;
            w.Said = [];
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

    /// <summary>What became of the fixer, for a user who set one; null when it was not asked about any of <paramref name="said"/>.</summary>
    private static string? OfFixer(IReadOnlyList<Low> said, ViewerFormats formats) =>
        said.Select(l => l.Fixer).FirstOrDefault(f => f is not null) is { } call ? $"The fixer you set, `{Plain(call.Fixer.Command)}`, {call.Outcome(formats)}"
        : said.Select(l => l.FixerProblem).FirstOrDefault(p => p is not null) is { } problem ? $"The fixer you set was not used: {Plain(problem)}." : null;

    internal static string Title(string machine, DiskShortage s) => $"{machine}: {Almost(s)}";

    private static string Almost(DiskShortage s) => $"almost no {(s.Files ? "room for new files" : "space left")} in {Plain(s.Mount)}";

    /// <summary>What the notice says: the first of <paramref name="all"/> in full, with what uses the most there, then the others in a line.</summary>
    internal static string Text(IReadOnlyList<DiskShortage> all, IReadOnlyList<(string Path, long Size)> largest, ViewerFormats formats,
        string? fixer = null)
    {
        var s = all[0];
        var place = s.Temp ? "the temporary folder" : "the home folder";
        return "Work there will soon fail. " + Left(s, formats)
            + (s.InMemory ? " This folder is kept in memory." : "") + "\n\n"
            + (largest.Count == 0 ? $"What uses the most in {place} is not known."
                : $"Uses the most in {place}: " + string.Join(", ", largest.Select(l =>
                    $"`{Plain(l.Path)}` ({(s.Files ? formats.Number(l.Size) + (l.Size == 1 ? " file" : " files") : Size(l.Size / 1024, formats))})")) + ".")
            + string.Concat(all.Skip(1).Select(o => $"\n\nAlso {Almost(o)}: {Left(o, formats)}"))
            + (fixer is null ? "" : "\n\n" + fixer)
            + "\n\nWhat you can do: "
            + (s.Temp ? "delete what no running work needs in the temporary folder." : "delete old build results, caches or downloads there, the largest first.")
            + " This message goes away by itself when there is room again.";
    }

    private static string Left(DiskShortage s, ViewerFormats formats) => s.Files
        ? $"{formats.Number(s.Free)} of {formats.Number(s.Total)} files can still be created."
        : $"{Size(s.Free, formats)} of {Size(s.Total, formats)} left.";

    private static string Size(long mb, ViewerFormats formats) =>
        mb < 1024 ? $"{formats.Number(mb)} MB" : $"{formats.Number(mb / 1024.0, mb < 10 * 1024 ? 1 : 0)} GB";

    public void Dispose() => _timer?.Dispose();
}

/// <summary><see cref="IFleetDiskNoticesHost"/> over the daemon's own polls and its questions to the user.</summary>
internal sealed class FleetDiskNoticesHost(FleetAllocations allocations, IFleetOveruseHost questions) : IFleetDiskNoticesHost
{
    public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() =>
        allocations.Pollers.Select(p => (p.Transport.Machine, p.Last is { State: "ok", Disk: { } disk } ? disk : null)).ToList();

    public async Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct)
    {
        // A connection of its own: the machine's polls must not wait for it.
        if (allocations.Poller(machine)?.Transport.ShellFor(["-s", "--", shortage.Temp ? "temp" : "home", shortage.Files ? "files" : "space"]) is not { } cmd) return [];
        return FleetDisk.ParseLargest(await ProcChain.RunShAsync(cmd.File, cmd.Args, FleetDisk.LargestScript, FleetDisk.LargestTimeout, ct).ConfigureAwait(false));
    }

    public bool Ask(OveruseQuestion question) => questions.Ask(question);
    public void Withdraw(string ownerProcessId, string questionId) => questions.Withdraw(ownerProcessId, questionId);

    public (FleetFixer? Fixer, string? Problem) Fixer() => allocations.FixerPath is { } path ? FleetFixer.Read(path) : (null, null);
    public Task<int>? StartFixer(FleetFixer fixer, string finding) => fixer.Start(finding);
}
