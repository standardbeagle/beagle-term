using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>One goal or one piece's goal as a host wrote it. It goes on whole, with what this build does not know in it.</summary>
/// <param name="Key">Names what the record is about; two copies of it have the same one.</param>
/// <param name="Hops">How often a host answered this record with another copy; bounded, so two hosts that never agree do not go on for ever.</param>
internal sealed record GoalRecord(string Key, bool IsGoal, string Raw, JsonElement Body, int Hops = 0)
{
    private static readonly string[] SaysTheSame = ["revision", "changedAt", "now", "nowAt"];

    /// <summary>It can be kept on every host. A link of a project that is only one host's is refused by all others, so none of them lacks it.</summary>
    public bool IsForEveryHost => IsGoal || (Text(Body, "project") is { } project && GoalProjects.IsEverywhere(project));

    public static IReadOnlyList<JsonElement> ListIn(JsonElement? answer, string name) =>
        answer is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone())] : [];

    public static IEnumerable<GoalRecord> Of(IEnumerable<JsonElement> goals, IEnumerable<JsonElement> links, int hops = 0)
    {
        foreach (var g in goals)
            if (Text(g, "id") is { } id) yield return new("goal\n" + id, true, g.GetRawText(), g, hops);
        foreach (var l in links)
            if (Text(l, "project") is { } project && Text(l, "piece") is { } piece) yield return new($"link\n{project}\n{piece}", false, l.GetRawText(), l, hops);
    }

    /// <summary>Whether two copies say the same. Every change of the user's has a version of its own; where a piece was last seen is no change of theirs.</summary>
    public bool SaysTheSameAs(GoalRecord other) => Raw == other.Raw || (Text(Body, "version") is { } version && version == Text(other.Body, "version")
        ? SaysTheSame.All(name => Same(Body, other.Body, name))
        : JsonElement.DeepEquals(Body, other.Body));

    private static bool Same(JsonElement a, JsonElement b, string name)
    {
        var (has, does) = (a.TryGetProperty(name, out var one), b.TryGetProperty(name, out var two));
        return has == does && (!has || JsonElement.DeepEquals(one, two));
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>A host that has not got the user's last changes. Not connected, it gets them when it is again.</summary>
internal sealed record GoalHostBehind(string HostKey, string Label, bool Connected);

/// <summary>
/// Brings the user's goals from host to host. A host never speaks to another, so the window's backend does it: one owner, whatever
/// page is open, reloaded or closed. Which copy holds is each host's own decision (<c>goal.merge</c>, docs/states/goal-copies.md);
/// this only sees to it that every copy gets there (docs/states/goal-carrier.md).
/// <list type="bullet">
/// <item>A change made on one host goes to every other connected one, and so does a copy that a host answers a merge with.</item>
/// <item>A host that connects is first compared with one that is level with the rest; what differs goes both ways. A change that is made
/// meanwhile waits in line for each host, so it is not lost between the two readings.</item>
/// <item>A host that goes away loses its line. It is compared again when it is back.</item>
/// </list>
/// One worker a host, one comparison at a time, <see cref="PerCall"/> records a call. What fails is tried again after a pause that doubles.
/// </summary>
internal sealed class GoalCarrier : IDisposable
{
    internal const int PerCall = 200;
    /// <summary>More than a host may hold (10,000 goals, 20,000 links). A line that is longer is given up for a new comparison.</summary>
    internal const int LongestLine = 40_000;
    private const int MaxHops = 8;
    private const int MaxPages = 400;
    internal static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(15);

    /// <summary>What is known of one host, connected or not. Everything in it is read and written under <see cref="_gate"/>.</summary>
    private sealed class Lane(string hostKey)
    {
        public readonly string HostKey = hostKey;
        public string Label = hostKey;
        /// <summary>Null while the host is away.</summary>
        public ISessionBridge? Bridge;
        public CancellationTokenSource? Connection;
        public EventSubscriptionTracker? Heard;
        /// <summary>It was compared with a host that is level with the rest, or is the first one here. What came after that is in its line.</summary>
        public bool Level;
        /// <summary>Counts what no line of it can tell: a change without an answer, and a line given up. A comparison that began before the last one leaves the host not level.</summary>
        public int Doubts;
        /// <summary>The doubts of before its last <see cref="SettleAsync">empty merge</see>: what it was asked until then is written or never will be.</summary>
        public int Settled;
        public bool Running;
        public bool Pausing;
        /// <summary>Its session server knows no goals, or keeps them in a newer file: left alone until it connects again.</summary>
        public bool Unable;
        /// <summary>The user changed something that this host has not got.</summary>
        public bool Behind;
        public readonly Dictionary<(string Key, string Raw), GoalRecord> Line = [];
        public List<GoalRecord> OnTheWay = [];
    }

    /// <summary>The host will not do this while it is connected, whatever is asked again.</summary>
    private sealed class UnableException(string why) : Exception(why);

    private readonly object _gate = new();
    private readonly Dictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _comparing = new(1, 1);
    private readonly EventSubscriptionTracker _connections = new();
    private readonly TimeProvider _time;
    private readonly Action _changed;
    private bool _disposed;

    /// <param name="changed">Told when a host got something, came or went: the page reads the goals again.</param>
    public GoalCarrier(Action changed, TimeProvider? time = null) => (_changed, _time) = (changed, time ?? TimeProvider.System);

    /// <summary>Hears of every host this window is connected to, whoever connected it. Nothing is connected for it.</summary>
    public void Follow(IEnumerable<ISessionBridgeManager> managers)
    {
        foreach (var manager in managers)
        {
            EventHandler<SessionBridgeConnectedEventArgs> onConnected = (_, e) =>
            {
                Connected(e.Config, e.Bridge);
                // Ended before it was listened to: its end will not be announced again.
                if (!ReferenceEquals(manager.TryGetConnectedBridge(e.Config), e.Bridge)) Gone(e.Bridge);
            };
            _connections.Track(() => manager.BridgeConnected += onConnected, () => manager.BridgeConnected -= onConnected);
        }
    }

    internal void Connected(TransportConfig config, ISessionBridge bridge)
    {
        if ((config.ServedByLocalDaemon ? TransportConfig.LocalConnectionKey : config.ConnectionKey) is not { } hostKey) return;
        var heard = new EventSubscriptionTracker();
        lock (_gate)
        {
            if (_disposed) return;
            if (!_lanes.TryGetValue(hostKey, out var lane)) _lanes[hostKey] = lane = new Lane(hostKey);
            if (ReferenceEquals(lane.Bridge, bridge)) return;
            End(lane);
            lane.Label = config.HostLabel;
            (lane.Bridge, lane.Connection, lane.Heard, lane.Unable) = (bridge, new CancellationTokenSource(), heard, false);
            Start(lane);
        }
        EventHandler onClosed = (_, _) => Gone(bridge);
        EventHandler<TransportDisconnectedEventArgs> onLost = (_, _) => Gone(bridge);
        try
        {
            heard.Track(() => bridge.Closed += onClosed, () => bridge.Closed -= onClosed);
            heard.Track(() => bridge.Disconnected += onLost, () => bridge.Disconnected -= onLost);
        }
        catch (ObjectDisposedException) { /* It has ended already. */ }
    }

    private void Gone(ISessionBridge bridge)
    {
        lock (_gate)
        {
            if (_lanes.Values.FirstOrDefault(l => ReferenceEquals(l.Bridge, bridge)) is not { } lane) return;
            End(lane);
        }
        _changed();
    }

    /// <summary>What was on its way may have arrived or not: the next comparison tells.</summary>
    private static void End(Lane lane)
    {
        lane.Behind |= lane.Line.Values.Concat(lane.OnTheWay).Any(r => r.IsForEveryHost);
        lane.Connection?.Cancel();
        lane.Heard?.Dispose();
        (lane.Bridge, lane.Connection, lane.Heard, lane.Level, lane.Running, lane.Pausing) = (null, null, null, false, false, false);
        lane.Line.Clear();
        lane.OnTheWay = [];
    }

    /// <summary>The user changed something on a host, which answered with what it wrote.</summary>
    public void Changed(string hostKey, IReadOnlyList<JsonElement> goals, IReadOnlyList<JsonElement> links)
    {
        lock (_gate)
        {
            var records = GoalRecord.Of(goals, links).ToList();
            if (records.Count == 0) return;
            if (records.Exists(r => r.IsForEveryHost))
                foreach (var away in _lanes.Values)
                    if (away.Bridge is null && !away.Unable && away.HostKey != hostKey) away.Behind = true;
            ToAllBut(hostKey, records);
        }
    }

    /// <summary>A host was asked for a change and gave no answer: compare it with another, which finds what it made.</summary>
    public void Unsure(string hostKey)
    {
        lock (_gate)
        {
            if (!_lanes.TryGetValue(hostKey, out var lane)) return;
            // Also while it is away: the change may be written there still, after it is back.
            Doubt(lane);
            Start(lane);
        }
    }

    /// <summary>The hosts that have not got the user's last changes, and will.</summary>
    public IReadOnlyList<GoalHostBehind> Behind()
    {
        lock (_gate)
            return [.. _lanes.Values.Where(l => !l.Unable && (l.Bridge is null ? l.Behind : l.Pausing && l.Line.Values.Any(r => r.IsForEveryHost)))
                .OrderBy(l => l.HostKey, StringComparer.Ordinal).Select(l => new GoalHostBehind(l.HostKey, l.Label, l.Bridge is not null))];
    }

    // ---- under the gate --------------------------------------------------------------------------------------------

    private void ToAllBut(string hostKey, IReadOnlyCollection<GoalRecord> records)
    {
        foreach (var lane in _lanes.Values)
            if (lane.HostKey != hostKey) ToLine(lane, records);
    }

    private void ToLine(Lane lane, IReadOnlyCollection<GoalRecord> records)
    {
        if (lane.Bridge is null || lane.Unable || records.Count == 0) return;
        foreach (var record in records) lane.Line.TryAdd((record.Key, record.Raw), record);
        if (lane.Line.Count > LongestLine)
        {
            lane.Line.Clear();
            Doubt(lane);
        }
        Start(lane);
    }

    /// <summary>It has to be compared again, also when a comparison is under way: that one may have read it before.</summary>
    private static void Doubt(Lane lane)
    {
        lane.Doubts++;
        lane.Level = false;
    }

    private void Start(Lane lane)
    {
        if (lane.Running || lane.Unable || _disposed || lane is not { Bridge: { } bridge, Connection: { } connection }) return;
        lane.Running = true;
        _ = Task.Run(() => WorkAsync(lane, bridge, connection.Token), CancellationToken.None);
    }

    // ---- one host's worker -----------------------------------------------------------------------------------------

    private async Task WorkAsync(Lane lane, ISessionBridge bridge, CancellationToken gone)
    {
        var pause = FirstPause;
        try
        {
            while (true)
            {
                bool level;
                List<GoalRecord> next = [];
                lock (_gate)
                {
                    if (gone.IsCancellationRequested || lane.Unable) return;
                    level = lane.Level;
                    if (level)
                    {
                        next = [.. lane.Line.Values.Take(PerCall)];
                        foreach (var record in next) lane.Line.Remove((record.Key, record.Raw));
                        lane.OnTheWay = next;
                        if (next.Count == 0) (lane.Running, lane.Behind) = (false, false);
                    }
                }
                if (level && next.Count == 0) break;
                try
                {
                    if (level) await BringAsync(lane, bridge, next, gone).ConfigureAwait(false);
                    else await CompareAsync(lane, bridge, gone).ConfigureAwait(false);
                    pause = FirstPause;
                }
                catch (UnableException ex)
                {
                    lock (_gate)
                    {
                        if (gone.IsCancellationRequested) return;
                        LeaveAlone(lane);
                    }
                    DiagnosticLog.Log($"[GoalCarrier] {lane.HostKey} takes no goals: {ex.Message}");
                    break;
                }
                catch (Exception ex) when (!gone.IsCancellationRequested)
                {
                    DiagnosticLog.Log($"[GoalCarrier] {lane.HostKey}: {ex.GetType().Name}; again in {pause.TotalMinutes:0} min");
                    lock (_gate)
                    {
                        if (gone.IsCancellationRequested) return;
                        foreach (var record in lane.OnTheWay) lane.Line.TryAdd((record.Key, record.Raw), record);
                        lane.OnTheWay = [];
                        lane.Pausing = true;
                    }
                    _changed();
                    await Task.Delay(pause, _time, gone).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (gone.IsCancellationRequested) return;
                        lane.Pausing = false;
                    }
                    pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
                }
            }
            _changed();
        }
        catch (Exception) when (gone.IsCancellationRequested) { /* The host went, or the window closes; its request may fail any way it likes. */ }
    }

    /// <summary>Its connection stays, so that it is not asked again before it connects anew.</summary>
    private static void LeaveAlone(Lane lane)
    {
        lane.Unable = true;
        (lane.Running, lane.Pausing, lane.Behind, lane.Level) = (false, false, false, false);
        lane.Line.Clear();
        lane.OnTheWay = [];
    }

    /// <summary>One call of a host's line. A copy that comes back other than it was sent holds there, so every other host gets it.</summary>
    private async Task BringAsync(Lane lane, ISessionBridge bridge, List<GoalRecord> records, CancellationToken gone)
    {
        var answer = await AskAsync(bridge, ProjectGoalCapabilityMethods.Merge, new()
        {
            ["goals"] = records.Where(r => r.IsGoal).Select(r => r.Body).ToArray(),
            ["links"] = records.Where(r => !r.IsGoal).Select(r => r.Body).ToArray(),
        }, gone).ConfigureAwait(false);
        var sent = records.ToLookup(r => r.Key);
        lock (_gate)
        {
            if (gone.IsCancellationRequested) return;
            lane.OnTheWay = [];
            ToAllBut(lane.HostKey, [.. GoalRecord.Of(GoalRecord.ListIn(answer, "goals"), GoalRecord.ListIn(answer, "links"))
                .Where(has => !sent[has.Key].Any(has.SaysTheSameAs))
                .Select(has => has with { Hops = sent[has.Key].Select(r => r.Hops).DefaultIfEmpty(0).Max() + 1 })
                .Where(has => has.Hops <= MaxHops)]);
        }
        // Records a host refuses are its own answer (a repository that is only there, no room), and no failure of this call.
        if (GoalRecord.ListIn(answer, "refused") is { Count: > 0 } refused)
            DiagnosticLog.Log($"[GoalCarrier] {lane.HostKey} did not take {refused.Count} of {records.Count} records");
    }

    /// <summary>
    /// Reads all that a host and one other hold, and puts what differs in line both ways. The other is level with the rest, so what it has
    /// they have, and what this one brings goes to them all. One that cannot be read now is passed over for the next; never for one that is
    /// not level while others are, or this host would count as level with hosts it was not compared with.
    /// </summary>
    private async Task CompareAsync(Lane lane, ISessionBridge bridge, CancellationToken gone)
    {
        await _comparing.WaitAsync(gone).ConfigureAwait(false);
        try
        {
            List<Lane> silent = [];
            while (true)
            {
                Lane? other;
                ISessionBridge otherBridge;
                CancellationToken otherGone;
                int doubts, otherDoubts;
                lock (_gate)
                {
                    // While this one waited for its turn, another's comparison may have found that it takes no goals: it is not asked again.
                    if (gone.IsCancellationRequested || lane.Level || lane.Unable) return;
                    var others = _lanes.Values.Where(l => l != lane && l is { Bridge: not null, Unable: false }).ToList();
                    if (others.Exists(l => l.Level)) others.RemoveAll(l => !l.Level);
                    other = others.Where(l => !silent.Contains(l)).OrderBy(l => l.Pausing).ThenByDescending(l => l.HostKey == TransportConfig.LocalConnectionKey)
                        .ThenBy(l => l.HostKey, StringComparer.Ordinal).FirstOrDefault();
                    if (other is null && others.Count > 0) throw new InvalidOperationException("No other host can be read now");
                    if (other is null)
                    {
                        // The first one here: the next to connect is compared with it.
                        lane.Level = true;
                        return;
                    }
                    // What others have still to get, the other host may not have yet, so its reading would not show it. From here on a change is
                    // put in this host's line as in every one's.
                    foreach (var one in _lanes.Values)
                        if (one != lane) foreach (var record in one.Line.Values.Concat(one.OnTheWay)) lane.Line.TryAdd((record.Key, record.Raw), record);
                    (otherBridge, otherGone) = (other.Bridge!, other.Connection!.Token);
                    (doubts, otherDoubts) = (lane.Doubts, other.Doubts);
                }
                await SettleAsync(lane, bridge, doubts, gone).ConfigureAwait(false);
                var here = await ReadAsync(bridge, gone).ConfigureAwait(false);
                Dictionary<string, GoalRecord> there;
                using (var both = CancellationTokenSource.CreateLinkedTokenSource(gone, otherGone))
                {
                    try
                    {
                        await SettleAsync(other, otherBridge, otherDoubts, both.Token).ConfigureAwait(false);
                        there = await ReadAsync(otherBridge, both.Token).ConfigureAwait(false);
                    }
                    catch (UnableException ex)
                    {
                        lock (_gate) if (ReferenceEquals(other.Bridge, otherBridge)) LeaveAlone(other);
                        DiagnosticLog.Log($"[GoalCarrier] {other.HostKey} takes no goals: {ex.Message}");
                        continue;
                    }
                    catch (Exception ex) when (!gone.IsCancellationRequested)
                    {
                        if (otherGone.IsCancellationRequested) continue;
                        DiagnosticLog.Log($"[GoalCarrier] {other.HostKey} could not be read to compare: {ex.GetType().Name}");
                        silent.Add(other);
                        continue;
                    }
                }
                lock (_gate)
                {
                    if (gone.IsCancellationRequested) return;
                    // It went or was replaced while it was read.
                    if (!ReferenceEquals(other.Bridge, otherBridge) || other.Unable) continue;
                    ToLine(lane, Differing(there, here));
                    ToAllBut(lane.HostKey, Differing(here, there));
                    // Where the other was not level no one was: these two are now, and the rest are compared with them. One that came into doubt
                    // since is compared again: its worker finds it not level.
                    lane.Level = lane.Doubts == doubts;
                    other.Level = other.Doubts == otherDoubts;
                    return;
                }
            }
        }
        catch (UnableException)
        {
            // Before the next comparison begins, or that one could choose this host and ask it once more.
            lock (_gate) if (!gone.IsCancellationRequested) LeaveAlone(lane);
            throw;
        }
        finally
        {
            _comparing.Release();
        }
    }

    /// <summary>
    /// A change that gave no answer in time may still wait there for git or GitHub and be written later, and a reading does not wait for it.
    /// An empty merge does, on whatever connection the change came. So one is asked before the host is read.
    /// </summary>
    private async Task SettleAsync(Lane lane, ISessionBridge bridge, int doubts, CancellationToken gone)
    {
        lock (_gate) if (lane.Settled >= doubts) return;
        await AskAsync(bridge, ProjectGoalCapabilityMethods.Merge, new() { ["goals"] = Array.Empty<object>(), ["links"] = Array.Empty<object>() }, gone).ConfigureAwait(false);
        lock (_gate) lane.Settled = Math.Max(lane.Settled, doubts);
    }

    private static List<GoalRecord> Differing(Dictionary<string, GoalRecord> of, Dictionary<string, GoalRecord> from) =>
        [.. of.Values.Where(r => !from.TryGetValue(r.Key, out var same) || !r.SaysTheSameAs(same))];

    private async Task<Dictionary<string, GoalRecord>> ReadAsync(ISessionBridge bridge, CancellationToken gone)
    {
        var all = new Dictionary<string, GoalRecord>(StringComparer.Ordinal);
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var answer = await AskAsync(bridge, ProjectGoalCapabilityMethods.Records, after is null ? [] : new() { ["after"] = after }, gone).ConfigureAwait(false);
            foreach (var record in GoalRecord.Of(GoalRecord.ListIn(answer, "goals"), GoalRecord.ListIn(answer, "links"))) all[record.Key] = record;
            var next = answer.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (next is null) return all;
            if (next == after) break;
            after = next;
        }
        throw new InvalidOperationException("The records have no end");
    }

    private async Task<JsonElement> AskAsync(ISessionBridge bridge, string method, Dictionary<string, object?> args, CancellationToken gone)
    {
        using var late = new CancellationTokenSource(ConnectedHosts.PerHostBudget, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(gone, late.Token);
        // The carrier is the desktop window's own: the daemon takes changes from no other.
        var response = await bridge.SendRequestAsync(method, WindowDeclaration.Local.Into(args), both.Token).ConfigureAwait(false);
        if (response.Error is not { } refusal) return response.Result ?? default;
        var reason = refusal.Code == JsonRpcProtocol.MethodNotFound ? "it does not know them" : RefusalReason.Of(refusal);
        if (reason is null or GoalRefusals.NotSaved or GoalRefusals.NotRead) throw new InvalidOperationException(reason ?? "refused");
        throw new UnableException(reason);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var lane in _lanes.Values) End(lane);
        }
        _connections.Dispose();
    }
}
