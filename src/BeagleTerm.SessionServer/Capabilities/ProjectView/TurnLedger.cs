namespace BeagleTerm.SessionServer.Capabilities.ProjectView;

/// <summary>
/// Each agent's turns, as its own hooks report them (<c>turn.report</c>, sent by <c>beaglectl turn hook</c> from
/// Claude Code's UserPromptSubmit, PostToolUse and Stop): the prompt the user submitted, the files its tools
/// wrote, and when it stopped. The project a turn belongs to is decided once, when its prompt is reported, from
/// where its terminal stands then — so a turn stays filed under its project after the terminal moves on or ends.
///
/// <para>
/// Bounds: <see cref="MaxTurnsPerProcess"/> per terminal and <see cref="MaxTurns"/> in all (oldest first out),
/// prompts clipped to <see cref="MaxPromptChars"/>, <see cref="MaxFilesPerTurn"/> paths per turn (the total is
/// still counted), and nothing older than <see cref="Retention"/>. In memory: a daemon restart forgets them, like
/// the terminals they describe.
/// </para>
/// </summary>
internal sealed class TurnLedger
{
    internal const int MaxTurnsPerProcess = 50;
    internal const int MaxTurns = 600;
    internal const int MaxPromptChars = 2000;
    internal const int MaxFilesPerTurn = 50;
    internal const int MaxPathChars = 1024;
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    internal static class Outcomes
    {
        public const string Running = "running";
        public const string Finished = "finished";
        public const string Superseded = "superseded";
        public const string Gone = "gone";
    }

    /// <summary>A turn as the ledger holds it; read through <see cref="ForProject"/>, which copies.</summary>
    internal sealed record Turn(
        string Id,
        string ProcessId,
        string ProjectKey,
        string? Agent,
        DateTime PromptAt,
        string? Prompt,
        DateTime? EndedAt,
        string Outcome,
        IReadOnlyList<string> Files,
        int FilesTotal);

    private sealed class Open
    {
        public required string Id;
        public required string ProcessId;
        public required string ProjectKey;
        public string? Agent;
        public DateTime PromptAt;
        public string? Prompt;
        public DateTime? EndedAt;
        public string Outcome = Outcomes.Running;
        public readonly List<string> Files = [];
        public readonly HashSet<string> Seen = new(StringComparer.Ordinal);
        public int FilesTotal;

        public Turn Freeze() => new(Id, ProcessId, ProjectKey, Agent, PromptAt, Prompt, EndedAt, Outcome, [.. Files], FilesTotal);
    }

    private readonly Lock _gate = new();
    private readonly List<Open> _turns = []; // oldest first
    private long _seq;

    /// <summary>A prompt was submitted in <paramref name="processId"/>: the turn before it (if still open) is superseded.</summary>
    public string Prompt(string processId, string projectKey, string? agent, string? prompt, DateTime now)
    {
        lock (_gate)
        {
            if (OpenOf(processId) is { } prior)
            {
                prior.Outcome = Outcomes.Superseded;
                prior.EndedAt = now;
            }
            var turn = new Open
            {
                Id = $"turn-{Interlocked.Increment(ref _seq)}",
                ProcessId = processId,
                ProjectKey = projectKey,
                Agent = agent,
                PromptAt = now,
                Prompt = Clip(prompt),
            };
            _turns.Add(turn);
            TrimLocked(processId, now);
            return turn.Id;
        }
    }

    /// <summary>A tool of <paramref name="processId"/>'s open turn wrote these files. False when no turn is open.</summary>
    public bool Files(string processId, IEnumerable<string> paths)
    {
        lock (_gate)
        {
            if (OpenOf(processId) is not { } turn) return false;
            foreach (var raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxPathChars || raw.Contains('\0')) continue;
                if (!turn.Seen.Add(raw)) continue;
                turn.FilesTotal++;
                if (turn.Files.Count < MaxFilesPerTurn) turn.Files.Add(raw);
            }
            return true;
        }
    }

    /// <summary>The agent in <paramref name="processId"/> stopped: its open turn finished. False when none was open.</summary>
    public bool Stop(string processId, DateTime now)
    {
        lock (_gate)
        {
            if (OpenOf(processId) is not { } turn) return false;
            turn.Outcome = Outcomes.Finished;
            turn.EndedAt = now;
            return true;
        }
    }

    /// <summary>Open turns of terminals that are no longer live end as <c>gone</c>.</summary>
    public void Retain(Func<string, bool> isLive, DateTime now)
    {
        lock (_gate)
        {
            foreach (var t in _turns)
                if (t.Outcome == Outcomes.Running && !isLive(t.ProcessId))
                {
                    t.Outcome = Outcomes.Gone;
                    t.EndedAt = now;
                }
            _turns.RemoveAll(t => now - t.PromptAt > Retention);
        }
    }

    /// <summary>The project's turns, newest first, at most <paramref name="max"/>.</summary>
    public IReadOnlyList<Turn> ForProject(string projectKey, int max)
    {
        lock (_gate)
        {
            var list = new List<Turn>();
            for (var i = _turns.Count - 1; i >= 0 && list.Count < max; i--)
                if (_turns[i].ProjectKey == projectKey) list.Add(_turns[i].Freeze());
            return list;
        }
    }

    internal int Count { get { lock (_gate) return _turns.Count; } }

    private Open? OpenOf(string processId)
    {
        for (var i = _turns.Count - 1; i >= 0; i--)
            if (_turns[i].ProcessId == processId)
                return _turns[i].Outcome == Outcomes.Running ? _turns[i] : null;
        return null;
    }

    private void TrimLocked(string processId, DateTime now)
    {
        _turns.RemoveAll(t => now - t.PromptAt > Retention);
        var mine = _turns.Where(t => t.ProcessId == processId).ToList();
        for (var i = 0; i < mine.Count - MaxTurnsPerProcess; i++) _turns.Remove(mine[i]);
        if (_turns.Count > MaxTurns) _turns.RemoveRange(0, _turns.Count - MaxTurns);
    }

    private static string? Clip(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Replace("\0", "").Trim();
        return s.Length <= MaxPromptChars ? s : s[..(MaxPromptChars - 1)] + "…";
    }
}
