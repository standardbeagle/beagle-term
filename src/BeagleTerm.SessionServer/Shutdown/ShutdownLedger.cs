using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>One live terminal as the ledger records it when a stop or replace is announced.</summary>
/// <param name="State">Its activity state at the announcement (<see cref="ActivityClassifier"/>'s vocabulary).</param>
/// <param name="Agent">The agent program it runs (<c>ManagedProcess.DetectedAgent</c>), or null for anything else.</param>
/// <param name="CommandLine">What it runs, joined: what the not-re-runnable patterns are matched against. Never logged.</param>
/// <param name="RunOnce">Its spawn said it must not run twice (<c>process.spawn {once}</c>, <c>op start --once</c>).</param>
internal sealed record LedgerTerminal(string ProcessId, string State, string? Agent, string? CommandLine, bool RunOnce = false);

/// <summary>What the next daemon does with one recorded terminal.</summary>
/// <param name="Restart">Start it again by itself (the window's restart / resume of the lost terminal).</param>
/// <param name="Continue">Once the restarted agent is idle at its prompt, type the continuation into it.</param>
/// <param name="Why">The reason in a word, for the log and the wire.</param>
/// <param name="Cut">The daemon that recorded it (its instance id): the cut a continue is once per.</param>
internal sealed record LedgerDecision(string ProcessId, bool Restart, bool Continue, string Why, string Cut, string Action)
{
    public object Wire() => new { restart = Restart, @continue = Continue, why = Why, cut = Cut, action = Action };
}

/// <summary>
/// Which commands are not safe to run again after a replace cut them off. Everything else is: a test run, a
/// build, a lint, an <c>op start</c> started over from the beginning gives the same answer, which is the
/// point of re-running it. A command that must not repeat says so (<c>op start --once</c>), or matches one of
/// the patterns here — deploys, pushes, publishes, merges. The list is data: the built-ins below, plus
/// <c>BEAGLE_NO_RERUN</c> (patterns separated by <c>;</c>). A pattern is words matched in order at word
/// boundaries anywhere in the command line, so <c>fleet-run --name x -- tman push-win</c> matches
/// <c>tman push-win</c>.
/// </summary>
internal static class RerunPolicy
{
    internal const string ExtraEnvVar = "BEAGLE_NO_RERUN";

    internal static readonly string[] BuiltIn =
    [
        "git push", "gh pr merge", "gh release create", "tman push-win", "tman install-win",
        "npm publish", "pnpm publish", "cargo publish", "dotnet nuget push", "docker push",
    ];

    /// <summary>The pattern a command line matches, or null when it is safe to run again.</summary>
    internal static string? NotRerunnable(string? commandLine, string? extra = null)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        extra ??= Environment.GetEnvironmentVariable(ExtraEnvVar);
        var patterns = BuiltIn.Concat((extra ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var pattern in patterns)
        {
            var words = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) continue;
            var regex = @"(?<![\w.-])" + string.Join(@"\s+", words.Select(Regex.Escape)) + @"(?![\w.-])";
            if (Regex.IsMatch(commandLine, regex, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))) return pattern;
        }
        return null;
    }
}

/// <summary>
/// What a replace (or stop) cut off, kept across it so the next daemon can bring it back by itself
/// (docs/features/shutdown-alerts.md, "What comes back by itself").
///
/// <para>
/// <b>Written by the daemon that is going.</b> When a stop or replace is announced it records every live terminal
/// with its activity state AT THE ANNOUNCEMENT — before the shutdown note makes an agent park and go idle, which is
/// exactly what the screen would say afterwards. A terminal that appears while the plan is pending is recorded when
/// first seen. When the plan proceeds, a recorded terminal that is no longer live is dropped: it exited or was
/// stopped during the wait, and a stopped thing must never come back. A cancelled plan drops its own records. A
/// stop with no plan (<c>server.shutdown {immediately}</c>) records at its final step.
/// </para>
/// <para>
/// <b>Read by the daemon that comes next.</b> Only records stamped with ANOTHER daemon's instance id are its to act
/// on. Restore asks about the casualties it found (<c>continuable</c> beside <c>resumable</c>): restart them by
/// themselves unless switched off or not re-runnable (<see cref="RerunPolicy"/>), and continue an agent unless it
/// was idle at the announcement (when in doubt — unknown — it continues: a stray "continue" at an idle prompt costs
/// little, a stranded agent is what this exists to end). The restart's spawn names the record it continues
/// (<c>process.spawn {continueOf}</c>) and <see cref="Take"/>s it — once: a taken record answers nothing again.
/// </para>
/// <para>
/// Bounded (<see cref="MaxEntries"/>, oldest out; <see cref="Ttl"/>), written atomically (temp + rename), and the
/// file is deleted when the last record is taken or expires. An unreadable file is empty, never fatal. Per instance:
/// it lives in the instance's data directory.
/// </para>
/// </summary>
internal sealed class ShutdownLedger
{
    internal const string FileName = "shutdown-ledger.json";

    /// <summary>The action a continuation names when the plan was called off rather than carried out.</summary>
    internal const string ActionCancelled = "cancelled";
    internal const int MaxEntries = 512;
    internal static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    /// <summary><c>off</c> (or 0/false/no): nothing comes back by itself; the tombstones offer Restart as before.</summary>
    internal const string AutoRestartEnvVar = "BEAGLE_AUTO_RESTART";

    private readonly string _path;
    private readonly string _instanceId;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private Dictionary<string, Entry>? _entries;

    public ShutdownLedger(string path, string? instanceId = null, TimeProvider? time = null)
    {
        _path = path;
        _instanceId = instanceId ?? SessionServer.InstanceId;
        _time = time ?? TimeProvider.System;
    }

    public static ShutdownLedger In(string dataDirectory) => new(Path.Combine(dataDirectory, FileName));

    /// <summary>Daemon-wide switch for the automatic restart, from <see cref="AutoRestartEnvVar"/>. Test seam.</summary>
    internal bool AutoRestart { get; set; } = MailboxPing.IsEnabled(Environment.GetEnvironmentVariable(AutoRestartEnvVar));

    /// <summary>The not-re-runnable patterns beyond the built-ins; null reads <see cref="RerunPolicy.ExtraEnvVar"/>. Test seam.</summary>
    internal string? ExtraNoRerun { get; set; }

    // ---- the daemon that is going ---------------------------------------------------------------------------

    /// <summary>
    /// Records the terminals not recorded yet by THIS daemon (a terminal's state is the one it had when first seen).
    /// <paramref name="action"/> is the plan's (<c>replace</c> / <c>stop</c>), for the words of the continuation.
    /// </summary>
    public void Record(string action, IReadOnlyList<LedgerTerminal> terminals)
    {
        if (terminals.Count == 0) return;
        lock (_gate)
        {
            var entries = Load();
            var now = _time.GetUtcNow();
            var added = 0;
            foreach (var t in terminals)
            {
                if (entries.TryGetValue(t.ProcessId, out var had) && had.Cut == _instanceId) continue;
                var noRerun = t.Agent is null ? (t.RunOnce ? "once" : RerunPolicy.NotRerunnable(t.CommandLine, ExtraNoRerun ?? Environment.GetEnvironmentVariable(RerunPolicy.ExtraEnvVar))) : null;
                entries[t.ProcessId] = new Entry
                {
                    Cut = _instanceId,
                    Action = action,
                    State = t.State,
                    Agent = t.Agent,
                    NoRerun = noRerun,
                    RecordedAt = now,
                };
                added++;
                ServerLog.Log($"shutdownLedger: recorded {t.ProcessId} state={t.State} agent={t.Agent ?? "-"}" +
                    (noRerun is null ? "" : $" not re-runnable ({(noRerun == "once" ? "once" : "matches '" + noRerun + "'")})"));
            }
            if (added == 0) return;
            Trim(entries);
            Save(entries);
        }
    }

    /// <summary>
    /// The plan proceeds: THIS daemon's records whose terminal is no longer live are dropped — it exited or was
    /// stopped during the wait, and must not come back.
    /// </summary>
    public void Settle(IReadOnlyCollection<string> liveIds)
    {
        lock (_gate)
        {
            var entries = Load();
            var live = liveIds as IReadOnlySet<string> ?? liveIds.ToHashSet(StringComparer.Ordinal);
            var gone = entries.Where(e => e.Value.Cut == _instanceId && !live.Contains(e.Key)).Select(e => e.Key).ToList();
            if (gone.Count == 0) return;
            foreach (var id in gone)
            {
                entries.Remove(id);
                ServerLog.Log($"shutdownLedger: dropped {id}: it ended before the server did (stopped, not cut off)");
            }
            Save(entries);
        }
    }

    /// <summary>
    /// The plan was cancelled: nothing of THIS daemon's is cut off. Returns what each record decided, so an agent
    /// the note made park can be told to carry on (<see cref="ShutdownPlanner"/> does).
    /// </summary>
    public IReadOnlyList<LedgerDecision> ForgetOwn()
    {
        lock (_gate)
        {
            var entries = Load();
            var own = entries.Where(e => e.Value.Cut == _instanceId).ToList();
            if (own.Count == 0) return [];
            foreach (var (id, _) in own) entries.Remove(id);
            ServerLog.Log($"shutdownLedger: the shutdown was cancelled; {own.Count} record(s) dropped");
            Save(entries);
            return own.Select(e => Decide(e.Key, e.Value)).ToList();
        }
    }

    // ---- the daemon that comes next ----------------------------------------------------------------------------

    /// <summary>What to do with a casualty a previous daemon recorded, or null when it recorded none (or it was taken).</summary>
    public LedgerDecision? Peek(string processId)
    {
        lock (_gate)
        {
            var entries = Load();
            return entries.TryGetValue(processId, out var e) && e.Cut != _instanceId ? Decide(processId, e) : null;
        }
    }

    /// <summary>The <c>continuable</c> answer for the ids a client asks about: only those a previous daemon recorded.</summary>
    public Dictionary<string, object>? Wire(IEnumerable<string>? ids)
    {
        if (ids is null) return null;
        Dictionary<string, object>? wire = null;
        foreach (var id in ids.Take(ProgramResumeStore.MaxAsked))
            if (Peek(id) is { } decision) (wire ??= new(StringComparer.Ordinal))[id] = decision.Wire();
        return wire;
    }

    /// <summary>The <c>continuable</c> answer for a request's <c>resumeFor</c> (an array of ids), or null when not asked.</summary>
    public Dictionary<string, object>? Wire(JsonElement? asked) =>
        asked is { ValueKind: JsonValueKind.Array } ids
            ? Wire(ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                .Where(id => id.Length is > 0 and <= 256))
            : null;

    /// <summary>
    /// A restart names the record it continues: the record is taken (once — a second spawn naming it finds nothing)
    /// and its decision returned. Null when there is none to take.
    /// </summary>
    public LedgerDecision? Take(string processId)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.TryGetValue(processId, out var e) || e.Cut == _instanceId) return null;
            entries.Remove(processId);
            Save(entries);
            var decision = Decide(processId, e);
            ServerLog.Log($"shutdownLedger: {processId} taken by its restart: continue={decision.Continue} ({decision.Why})");
            return decision;
        }
    }

    /// <summary>
    /// The rule, in one place. Restart: on, and re-runnable. Continue: an agent that was not idle at the
    /// announcement — working, waiting on the user, or unknown.
    /// </summary>
    private LedgerDecision Decide(string processId, Entry e)
    {
        var agent = e.Agent is not null;
        var idle = e.State == ActivityClassifier.Idle;
        var restart = AutoRestart && e.NoRerun is null;
        var cont = agent && !idle;
        var why = !AutoRestart ? "auto-restart-off"
            : e.NoRerun is not null ? (e.NoRerun == "once" ? "run-once" : "not-rerunnable")
            : !agent ? "cut-off"
            : idle ? "agent-was-idle"
            : e.State == ActivityClassifier.Working ? "agent-was-working"
            : e.State == ActivityClassifier.NeedsInput ? "agent-was-waiting"
            : "agent-state-unknown";
        return new LedgerDecision(processId, restart, cont, why, e.Cut, e.Action);
    }

    // ---- storage -------------------------------------------------------------------------------------------------

    private void Trim(Dictionary<string, Entry> entries)
    {
        while (entries.Count > MaxEntries)
            entries.Remove(entries.MinBy(kv => kv.Value.RecordedAt).Key);
    }

    private Dictionary<string, Entry> Load()
    {
        if (_entries is null)
        {
            try
            {
                _entries = File.Exists(_path)
                    ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path)) ?? new(StringComparer.Ordinal)
                    : new(StringComparer.Ordinal);
                _entries = new Dictionary<string, Entry>(_entries.Where(e => e.Value.Cut is { Length: > 0 }), StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                ServerLog.Log($"shutdownLedger: unreadable ({ex.GetType().Name}); starting empty");
                _entries = new(StringComparer.Ordinal);
            }
        }
        var now = _time.GetUtcNow();
        var expired = _entries.Where(e => now - e.Value.RecordedAt > Ttl).Select(e => e.Key).ToList();
        if (expired.Count > 0)
        {
            foreach (var id in expired) _entries.Remove(id);
            ServerLog.Log($"shutdownLedger: {expired.Count} record(s) expired unclaimed");
            Save(_entries);
        }
        return _entries;
    }

    private void Save(Dictionary<string, Entry> entries)
    {
        var tmp = _path + ".tmp";
        try
        {
            if (entries.Count == 0)
            {
                if (File.Exists(_path)) File.Delete(_path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entries);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            // Losing it costs the automatic restart: the tombstones still offer Restart.
            ServerLog.Log($"shutdownLedger: not saved ({ex.GetType().Name})");
            try { File.Delete(tmp); } catch { }
        }
    }

    internal sealed class Entry
    {
        public string Cut { get; set; } = "";
        public string Action { get; set; } = ShutdownPlanner.ActionReplace;
        public string State { get; set; } = ActivityClassifier.Unknown;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Agent { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NoRerun { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
    }
}
