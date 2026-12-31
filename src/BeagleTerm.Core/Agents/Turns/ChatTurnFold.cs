namespace BeagleTerm.Agents.Turns;

/// <summary>
/// The kinds a turn's tool call is typed as, shared by every adapter (design §4.6). ACP's own
/// kinds map one to one; /claude's tool names are mapped onto them. <see cref="Question"/> is an
/// agent asking the user something (<c>AskUserQuestion</c>), <see cref="Plan"/> one it hands over to be approved
/// (<c>ExitPlanMode</c>) — neither is ever folded.
/// </summary>
public static class ChatToolKinds
{
    public const string Read = "read";
    public const string Edit = "edit";
    public const string Delete = "delete";
    public const string Move = "move";
    public const string Search = "search";
    public const string Execute = "execute";
    public const string Think = "think";
    public const string Fetch = "fetch";
    public const string Question = "question";
    public const string Plan = "plan";
    public const string Other = "other";

    /// <summary>A known kind as it is, anything else as <see cref="Other"/>.</summary>
    public static string Normalize(string? kind) => kind switch
    {
        Read or Edit or Delete or Move or Search or Execute or Think or Fetch or Question or Plan => kind,
        _ => Other,
    };
}

/// <summary>A tool call's status, ACP's four plus <see cref="Interrupted"/>: still open when its turn ended.</summary>
public static class ChatToolStatuses
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Interrupted = "interrupted";

    public static string? Normalize(string? status) => status switch
    {
        Pending or InProgress or Completed or Failed => status,
        _ => null,
    };

    public static bool IsOpen(string status) => status is Pending or InProgress;
}

/// <summary>Where a turn stands: <see cref="Running"/>, then exactly one of the three ends.</summary>
public static class ChatTurnStates
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    /// <summary>The end a turn outcome (<see cref="AgentTurnOutcomes"/>) means for its fold.</summary>
    public static string FromOutcome(string? outcome) => outcome switch
    {
        AgentTurnOutcomes.Cancelled => Stopped,
        AgentTurnOutcomes.Failed or AgentTurnOutcomes.Exited => Failed,
        _ => Completed,
    };
}

/// <summary>
/// ONE agent turn, reduced to the work fold the chat renders (design §4.6, D16/D17): the turn's tool
/// calls fold into one line with typed counts, and the agent's interim prose goes inside it when it
/// is short narration. The daemon owns this reduction; the window renders the snapshot and never
/// reduces raw events itself.
///
/// <para>
/// Adapter-neutral. An adapter's mapper (<see cref="AcpTurnMapper"/>, <see cref="ClaudeTurnMapper"/>)
/// turns its wire into the calls below; nothing here knows which wire it was. Not thread-safe: the
/// owner serialises the calls (one lock per fold).
/// </para>
/// <para>
/// What is never folded: a failed call (the line turns red and the row stays under it), a call
/// waiting on a permission prompt, an agent's question, and — while the turn runs — the running
/// call. A turn with no tool calls has no fold at all, unless the user stopped it (the line then
/// says so).
/// </para>
/// </summary>
public sealed class ChatTurnFold
{
    /// <summary>Rows carried on the wire; the rest are counted, never listed. Which ones: <see cref="ListedRows"/>.</summary>
    public const int MaxRows = 200;
    /// <summary>Calls tracked at all. A turn past this is pathological; later calls are counted only.</summary>
    public const int MaxTrackedCalls = 4096;
    public const int MaxTitleChars = 160;
    public const int MaxPathChars = 400;
    /// <summary>Terminals kept per call (<see cref="ChatTurnFoldRow.Terminals"/>); an id longer than <see cref="MaxTerminalIdChars"/> is dropped.</summary>
    public const int MaxTerminalsPerCall = 16;
    public const int MaxTerminalIdChars = 128;
    /// <summary>Interim prose shorter than this (and not a question) is narration, folded with the work.</summary>
    public const int NarrationChars = 300;

    private sealed class Segment(int index, string key)
    {
        public int Index { get; } = index;
        public string Key { get; } = key;
        public long Chars { get; set; }
        /// <summary>The last non-whitespace character seen: a <c>?</c> makes the passage a question.</summary>
        public char Last { get; set; }
    }

    private sealed class Row(string id, int order, int afterSeg)
    {
        public string Id { get; } = id;
        public int Order { get; } = order;
        /// <summary>How many text segments began before this call: it sits after segment <c>AfterSeg - 1</c>.</summary>
        public int AfterSeg { get; } = afterSeg;
        public string Kind { get; set; } = ChatToolKinds.Other;
        public string Title { get; set; } = "tool";
        public string? Path { get; set; }
        public string Status { get; set; } = ChatToolStatuses.Pending;
        public bool AwaitingUser { get; set; }
        public string? Parent { get; set; }
        /// <summary>The terminals its content names, in the order named.</summary>
        public List<string>? Terminals { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
    }

    private readonly TimeProvider _time;
    private readonly List<Segment> _segments = [];
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly List<Row> _order = [];
    private int _untracked;
    private bool _textOpen;
    private bool _awaitingUser;
    private string? _latestId;

    public ChatTurnFold(long ordinal, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        Ordinal = ordinal;
        StartedAt = _time.GetUtcNow();
    }

    public long Ordinal { get; }
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? EndedAt { get; private set; }
    public string State { get; private set; } = ChatTurnStates.Running;
    public bool Ended => State != ChatTurnStates.Running;

    /// <summary>Whether the turn has anything to fold: a tool call, or a stop to report.</summary>
    public bool HasFold => _order.Count > 0 || _untracked > 0 || State == ChatTurnStates.Stopped;

    /// <summary>The key of the text segment open now (what a streamed delta belongs to), or null.</summary>
    public string? OpenSegmentKey => _textOpen && _segments.Count > 0 ? _segments[^1].Key : null;

    // ---- the common turn-event shape: what every adapter's mapper calls ---------------------------

    /// <summary>
    /// The agent's prose. Continues the open segment, or begins a new one after a tool call — or when
    /// <paramref name="key"/> names a different message (an adapter whose wire identifies messages).
    /// Returns the key of the segment it went into. Ignored once the turn has ended.
    /// </summary>
    public string? Text(string chunk, string? key = null)
    {
        if (Ended || string.IsNullOrEmpty(chunk)) return null;
        var open = _textOpen && _segments.Count > 0 ? _segments[^1] : null;
        if (open is null || (key is not null && !string.Equals(open.Key, key, StringComparison.Ordinal)))
        {
            // A key is unique within the turn: prose of one message resumed after its own tool call is a
            // segment of its own.
            var segKey = key ?? $"{Ordinal}:{_segments.Count}";
            if (key is not null && _segments.Any(s => s.Key == segKey)) segKey = $"{key}#{_segments.Count}";
            open = new Segment(_segments.Count, segKey);
            _segments.Add(open);
            _textOpen = true;
        }
        open.Chars = open.Chars + chunk.Length; // not `+=`: the event-subscription lint reads that as a subscription
        for (var i = chunk.Length - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(chunk[i])) continue;
            open.Last = chunk[i];
            break;
        }
        return open.Key;
    }

    /// <summary>A tool call began (or was first heard of). A known id is an update. Returns whether the fold changed.</summary>
    public bool ToolStarted(string id, string? kind, string? title, string? path, string? status = null, string? parent = null,
        IReadOnlyList<string>? terminals = null)
    {
        if (Ended || string.IsNullOrEmpty(id)) return false;
        _textOpen = false;
        if (_rows.ContainsKey(id)) return ToolUpdated(id, status, title, kind, path, terminals);
        if (_rows.Count >= MaxTrackedCalls)
        {
            _untracked++;
            return true;
        }

        var row = new Row(id, _order.Count, _segments.Count)
        {
            Kind = ChatToolKinds.Normalize(kind),
            Title = Clip(title, MaxTitleChars) ?? kind ?? "tool",
            Path = Clip(path, MaxPathChars),
            Status = ChatToolStatuses.Normalize(status) ?? ChatToolStatuses.Pending,
            Parent = parent,
            StartedAt = _time.GetUtcNow(),
        };
        if (!ChatToolStatuses.IsOpen(row.Status)) row.EndedAt = row.StartedAt;
        AddTerminals(row, terminals);
        _rows[id] = row;
        _order.Add(row);
        _latestId = id;
        return true;
    }

    /// <summary>
    /// A sparse update to a call: absent fields mean unchanged. An update for a call never seen to
    /// start is materialised — a reconnect or an agent that reports only updates still has work to show.
    /// Returns whether anything the fold shows changed.
    /// </summary>
    public bool ToolUpdated(string id, string? status, string? title = null, string? kind = null, string? path = null,
        IReadOnlyList<string>? terminals = null)
    {
        if (Ended || string.IsNullOrEmpty(id)) return false;
        if (!_rows.TryGetValue(id, out var row))
            return ToolStarted(id, kind, title, path, status ?? ChatToolStatuses.InProgress, terminals: terminals);

        var changed = false;
        if (Clip(title, MaxTitleChars) is { } t && t != row.Title) { row.Title = t; changed = true; }
        if (kind is not null && ChatToolKinds.Normalize(kind) is var k && k != row.Kind) { row.Kind = k; changed = true; }
        if (Clip(path, MaxPathChars) is { } p && p != row.Path) { row.Path = p; changed = true; }
        if (ChatToolStatuses.Normalize(status) is { } s && s != row.Status)
        {
            row.Status = s;
            // The prompt was answered one way or the other: the call moved on.
            row.AwaitingUser = false;
            row.EndedAt = ChatToolStatuses.IsOpen(s) ? null : _time.GetUtcNow();
            changed = true;
        }
        return AddTerminals(row, terminals) | changed;
    }

    /// <summary>
    /// Adds the terminals a call's content names (an agent may repeat them on each update, or drop them from a later
    /// one: what a call ran stays its own). Returns whether one was new.
    /// </summary>
    private static bool AddTerminals(Row row, IReadOnlyList<string>? terminals)
    {
        var added = false;
        foreach (var id in terminals ?? [])
        {
            if (id.Length is 0 or > MaxTerminalIdChars || row.Terminals?.Contains(id) == true) continue;
            if (row.Terminals?.Count >= MaxTerminalsPerCall) break;
            (row.Terminals ??= []).Add(id);
            added = true;
        }
        return added;
    }

    /// <summary>
    /// The agent is blocked on a permission prompt — for call <paramref name="toolId"/> when it names
    /// one this turn knows, else for the turn as a whole.
    /// </summary>
    public bool AwaitUser(string? toolId)
    {
        if (Ended) return false;
        if (toolId is not null && _rows.TryGetValue(toolId, out var row))
        {
            if (row.AwaitingUser) return false;
            row.AwaitingUser = true;
            return true;
        }
        if (_awaitingUser) return false;
        _awaitingUser = true;
        return true;
    }

    /// <summary>The user answered the prompt (or it was released): nothing is blocked on them now.</summary>
    public bool UserAnswered()
    {
        if (Ended) return false;
        var changed = _awaitingUser;
        _awaitingUser = false;
        foreach (var row in _order)
        {
            if (!row.AwaitingUser) continue;
            row.AwaitingUser = false;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// The turn is over (<see cref="ChatTurnStates"/>). A call left open will never report again: it
    /// becomes <see cref="ChatToolStatuses.Interrupted"/> and its clock stops. Idempotent.
    /// </summary>
    public bool End(string state)
    {
        if (Ended) return false;
        State = state == ChatTurnStates.Running ? ChatTurnStates.Completed : state;
        var now = _time.GetUtcNow();
        EndedAt = now;
        _textOpen = false;
        _awaitingUser = false;
        foreach (var row in _order)
        {
            row.AwaitingUser = false;
            if (!ChatToolStatuses.IsOpen(row.Status)) continue;
            row.Status = ChatToolStatuses.Interrupted;
            row.EndedAt = now;
        }
        return true;
    }

    // ---- the reduction ------------------------------------------------------------------------

    private bool RowFolded(Row row)
        => !(row.Status == ChatToolStatuses.Failed
             || row.AwaitingUser
             || row.Kind is ChatToolKinds.Question or ChatToolKinds.Plan
             || (!Ended && ChatToolStatuses.IsOpen(row.Status)));

    /// <summary>
    /// Interim prose (a tool call came after it) that is short narration: under
    /// <see cref="NarrationChars"/> and not a question. Longer interim prose stays in front — hiding
    /// a finding because of where it fell in the turn is the failure to avoid. The answer (no call
    /// after it) is never folded.
    /// </summary>
    private bool SegmentFolded(Segment seg)
        => seg.Chars < NarrationChars
           && seg.Last != '?'
           && _order.Any(r => r.AfterSeg > seg.Index);

    /// <summary>
    /// Which rows a turn of more than <see cref="MaxRows"/> calls lists; null when it lists them all. What must stay
    /// in front is never the part left out: first a call that runs or waits on the user, then one that names a terminal
    /// (its command may outlive the call, and the window shows the terminal and its Stop in the row), then a failure —
    /// the latest of each first — and the turn's first calls in the room that is left.
    /// </summary>
    private HashSet<Row>? ListedRows()
    {
        if (_order.Count <= MaxRows) return null;
        static int Rank(Row r) => r.AwaitingUser || ChatToolStatuses.IsOpen(r.Status) ? 0
            : r.Terminals is { Count: > 0 } ? 1
            : r.Status == ChatToolStatuses.Failed || r.Kind is ChatToolKinds.Question or ChatToolKinds.Plan ? 2 : 3;
        return _order.OrderBy(Rank).ThenBy(r => Rank(r) < 3 ? -r.Order : r.Order).Take(MaxRows).ToHashSet();
    }

    /// <summary>The turn as the window renders it, at this moment.</summary>
    public ChatTurnFoldSnapshot Snapshot()
    {
        var now = _time.GetUtcNow();
        var rows = new List<ChatTurnFoldRow>(Math.Min(_order.Count, MaxRows));
        var listed = ListedRows();
        int edits = 0, commands = 0, commandsFailed = 0, reads = 0, searches = 0, fetches = 0, other = 0;
        var failed = 0;
        var editPaths = new HashSet<string>(StringComparer.Ordinal);
        var readPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in _order)
        {
            var isFailed = row.Status == ChatToolStatuses.Failed;
            if (isFailed) failed++;
            switch (row.Kind)
            {
                case ChatToolKinds.Edit or ChatToolKinds.Delete or ChatToolKinds.Move:
                    if (editPaths.Add(row.Path ?? "\0" + row.Id)) edits++;
                    break;
                case ChatToolKinds.Read:
                    if (readPaths.Add(row.Path ?? "\0" + row.Id)) reads++;
                    break;
                case ChatToolKinds.Execute:
                    commands++;
                    if (isFailed) commandsFailed++;
                    break;
                case ChatToolKinds.Search: searches++; break;
                case ChatToolKinds.Fetch: fetches++; break;
                case ChatToolKinds.Question or ChatToolKinds.Plan: break;
                default: other++; break;
            }
            if (listed is null || listed.Contains(row))
            {
                rows.Add(new ChatTurnFoldRow(row.Id, row.Kind, row.Title, row.Path, row.Status, row.AfterSeg,
                    RowFolded(row), row.AwaitingUser, row.Parent,
                    (long)((row.EndedAt ?? now) - row.StartedAt).TotalMilliseconds, row.Terminals?.ToArray()));
            }
        }

        var segments = new List<ChatTurnFoldSegment>(_segments.Count);
        var firstFoldedSeg = int.MaxValue;
        foreach (var seg in _segments)
        {
            var folded = SegmentFolded(seg);
            if (folded && seg.Index < firstFoldedSeg) firstFoldedSeg = seg.Index;
            segments.Add(new ChatTurnFoldSegment(seg.Key, seg.Index, folded));
        }
        var firstRowSeg = _order.Count > 0 ? _order[0].AfterSeg : _segments.Count;
        var anchor = Math.Min(firstFoldedSeg, firstRowSeg);

        ChatTurnFoldLatest? latest = null;
        if (_latestId is not null && _rows.TryGetValue(_latestId, out var last))
            latest = new ChatTurnFoldLatest(last.Id, last.Kind, last.Title, last.Status);

        return new ChatTurnFoldSnapshot(
            Ordinal, State, StartedAt.ToUnixTimeMilliseconds(), EndedAt?.ToUnixTimeMilliseconds(),
            (long)((EndedAt ?? now) - StartedAt).TotalMilliseconds,
            new ChatTurnFoldCounts(_order.Count + _untracked, edits, commands, commandsFailed, reads, searches,
                fetches, other, failed),
            latest, rows, Math.Max(0, _order.Count - rows.Count) + _untracked, segments, anchor, HasFold,
            _awaitingUser);
    }

    private static string? Clip(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        var newline = s.IndexOfAny(['\r', '\n']);
        if (newline > 0) s = s[..newline] + " …";
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}

public sealed record ChatTurnFoldCounts(
    int Tools, int Edits, int Commands, int CommandsFailed, int Reads, int Searches, int Fetches, int Other, int Failed);

public sealed record ChatTurnFoldLatest(string Id, string Kind, string Title, string Status);

/// <param name="AfterSeg">How many text segments began before this call.</param>
/// <param name="Ms">How long the call ran (so far, while it runs).</param>
/// <param name="Terminals">
/// The terminal ids its content names (ACP <c>{type: "terminal"}</c>), so a window can show them in the call. An id is
/// the agent's word: only a terminal this daemon announced (<c>acp.terminal</c>) is one of ours.
/// </param>
public sealed record ChatTurnFoldRow(
    string Id, string Kind, string Title, string? Path, string Status, int AfterSeg, bool Folded,
    bool AwaitingUser, string? Parent, long Ms, IReadOnlyList<string>? Terminals = null);

/// <param name="Key">The segment's identity on the wire: what the window's message for it carries.</param>
public sealed record ChatTurnFoldSegment(string Key, int Index, bool Folded);

/// <summary>
/// One turn's fold as it goes on the wire (<c>acp.turnFold</c>, <c>acp.attached</c>). Every snapshot
/// is whole: a window applies the latest and keeps no history of its own.
/// </summary>
/// <param name="AnchorSegment">
/// Where the fold line sits: before the first text segment at or after this index (D17: your
/// message, the work, the answer). Segments before it are prose the agent wrote before any work.
/// </param>
/// <param name="AwaitingUser">A permission prompt that names no call of this turn is up.</param>
public sealed record ChatTurnFoldSnapshot(
    long Ordinal, string State, long StartedAt, long? EndedAt, long ElapsedMs, ChatTurnFoldCounts Counts,
    ChatTurnFoldLatest? Latest, IReadOnlyList<ChatTurnFoldRow> Rows, int RowsOmitted,
    IReadOnlyList<ChatTurnFoldSegment> Segments, int AnchorSegment, bool HasFold, bool AwaitingUser)
{
    public bool Final => State != ChatTurnStates.Running;

    /// <summary>The wire shape: camelCase, nulls left out of the rows.</summary>
    public Dictionary<string, object?> ToWire() => new()
    {
        ["ordinal"] = Ordinal,
        ["state"] = State,
        ["startedAt"] = StartedAt,
        ["endedAt"] = EndedAt,
        ["elapsedMs"] = ElapsedMs,
        ["counts"] = new Dictionary<string, object?>
        {
            ["tools"] = Counts.Tools,
            ["edits"] = Counts.Edits,
            ["commands"] = Counts.Commands,
            ["commandsFailed"] = Counts.CommandsFailed,
            ["reads"] = Counts.Reads,
            ["searches"] = Counts.Searches,
            ["fetches"] = Counts.Fetches,
            ["other"] = Counts.Other,
            ["failed"] = Counts.Failed,
        },
        ["latest"] = Latest is null ? null : new Dictionary<string, object?>
        {
            ["id"] = Latest.Id, ["kind"] = Latest.Kind, ["title"] = Latest.Title, ["status"] = Latest.Status,
        },
        ["rows"] = Rows.Select(r =>
        {
            var row = new Dictionary<string, object?>
            {
                ["id"] = r.Id, ["kind"] = r.Kind, ["title"] = r.Title, ["status"] = r.Status,
                ["afterSeg"] = r.AfterSeg, ["folded"] = r.Folded, ["ms"] = r.Ms,
            };
            if (r.Path is not null) row["path"] = r.Path;
            if (r.AwaitingUser) row["awaitingUser"] = true;
            if (r.Parent is not null) row["parent"] = r.Parent;
            if (r.Terminals is { Count: > 0 }) row["terminals"] = r.Terminals;
            return row;
        }).ToList(),
        ["rowsOmitted"] = RowsOmitted,
        ["segments"] = Segments.Select(s => new Dictionary<string, object?>
        {
            ["key"] = s.Key, ["index"] = s.Index, ["folded"] = s.Folded,
        }).ToList(),
        ["anchorSegment"] = AnchorSegment,
        ["hasFold"] = HasFold,
        ["awaitingUser"] = AwaitingUser,
    };
}
