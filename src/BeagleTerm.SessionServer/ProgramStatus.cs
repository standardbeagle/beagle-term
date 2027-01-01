using System.Collections.Immutable;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One record of the Program Status Protocol (OSC 7501, rev 0.4 —
/// https://www.superlogical.com/rex/docs/build/program-status): what a program in a terminal says it is
/// doing, under an id. THE public shape — <c>process.activity</c> / <c>process.listActivity</c> carry it as
/// <c>programStatus</c>, and the <c>process.programStatus</c> event carries one of it — so anything that wants
/// to react to a program's own word (the posts system's "Program Question" fallback, a plugin) reads this,
/// never the escape sequence. docs/features/program-status.md documents it.
/// </summary>
/// <param name="Id">The record's path (<c>build/test</c>); null for the root record.</param>
/// <param name="State"><c>idle</c> | <c>working</c> | <c>done</c> | <c>blocked</c> | <c>error</c>.</param>
/// <param name="Kind"><c>permission</c> | <c>question</c> | <c>auth</c>, only with <c>blocked</c>.</param>
/// <param name="Progress">0-100 with <c>working</c> / <c>blocked</c>; null is indeterminate.</param>
/// <param name="App">The record's OWN <c>app</c>; <see cref="ProgramStatusView.EffectiveApp"/> inherits.</param>
/// <param name="Title">Decoded, control-free, invisible formatting disarmed. Untrusted text: never markup.</param>
/// <param name="Msg">As <paramref name="Title"/>.</param>
/// <param name="UpdatedAt">When the report that made it arrived (UTC).</param>
/// <param name="Source">
/// Which sequence made it: <c>osc7501</c>, or an alias — <c>beagle-state</c> (<c>OSC 1337;BeagleState=</c>),
/// <c>beagle-status</c> (<c>OSC 1337;BeagleStatus=</c>), <c>osc9-4</c> (ConEmu progress) — or, for an agent that reports
/// nothing, its <c>notification</c> (OSC 9, 777, 99) or its <c>bell</c> (<see cref="ProgramStatusSet.ApplyNotification"/>).
/// </param>
internal sealed record ProgramStatusRecord(
    string? Id, string State, string? Kind, int? Progress, string? App, string? Title, string? Msg,
    DateTime UpdatedAt, string Source);

/// <summary>A record as shown: with the <c>app</c> it inherits from its nearest ancestor that has one.</summary>
internal sealed record ProgramStatusView(ProgramStatusRecord Record, string? EffectiveApp)
{
    /// <summary>
    /// Whether two records say the same thing — everything but when it was last said. A program that re-states its
    /// record (the same state, words and progress) renews its age (<see cref="ProgramStatusSet.ExpireStaleWorking"/>)
    /// and is not news: it is no new frame to a window and no <c>process.programStatus</c> event.
    /// </summary>
    public bool SaysTheSame(ProgramStatusView other) =>
        EffectiveApp == other.EffectiveApp && Record with { UpdatedAt = default } == other.Record with { UpdatedAt = default };

    /// <summary><see cref="SaysTheSame"/> over two lists, in order.</summary>
    public static bool SameContent(IReadOnlyList<ProgramStatusView>? a, IReadOnlyList<ProgramStatusView>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
        for (var i = 0; i < (a?.Count ?? 0); i++)
            if (!a![i].SaysTheSame(b![i])) return false;
        return true;
    }
}

/// <summary>
/// The OSC 7501 parser: the spec's grammar, keys, and limits, exactly. Returns a <see cref="Report"/>, the
/// feature-detection <see cref="Query"/>, or null for a report the terminal must ignore or discard. Nothing
/// here touches a record: every pair is checked first, so a discarded report applies nothing.
/// </summary>
internal static class ProgramStatusProtocol
{
    public const string Code = "7501";

    public const string Idle = "idle";
    public const string Working = "working";
    public const string Done = "done";
    public const string Blocked = "blocked";
    public const string Error = "error";
    public const string Clear = "clear";

    public const string Permission = "permission";
    public const string Question = "question";
    public const string Auth = "auth";

    public const string SourceOsc7501 = "osc7501";
    public const string SourceBeagleState = "beagle-state";
    public const string SourceBeagleStatus = "beagle-status";
    public const string SourceOsc94 = "osc9-4";
    public const string SourceNotification = "notification";
    public const string SourceBell = "bell";

    /// <summary>
    /// Whether a record from <paramref name="source"/> holds only until a key that can answer it or the program's next
    /// output: such a sequence says that something is asked, and nothing says when that is over.
    /// </summary>
    internal static bool EndsWhenAnswered(string source) => source is SourceBeagleState or SourceNotification or SourceBell;

    /// <summary>Whole sequence, OSC through ST.</summary>
    public const int MaxSequenceBytes = 4096;
    public const int MaxKeyBytes = 16;
    public const int MaxMsgEncoded = 2732;
    public const int MaxMsgDecoded = 2048;
    public const int MaxTitleEncoded = 256;
    public const int MaxTitleDecoded = 192;
    public const int MaxAppBytes = 32;
    public const int MaxIdBytes = 128;
    public const int MaxSegmentBytes = 32;
    public const int MaxIdDepth = 8;

    /// <summary>
    /// The feature-detection reply. It names what this terminal accepts and contains nothing from any report —
    /// the only bytes the protocol ever writes back.
    /// </summary>
    public const string QueryReply = "\u001b]7501;?:states=idle,working,done,blocked,error:kinds=permission,question,auth\u001b\\";

    internal abstract record Parsed;

    /// <summary><c>OSC 7501 ; ? ST</c>: answer with <see cref="QueryReply"/>.</summary>
    internal sealed record Query : Parsed
    {
        public static readonly Query Instance = new();
    }

    /// <param name="Id">Null addresses the root record (or, with <c>clear</c>, every record).</param>
    internal sealed record Report(string State, string? Id = null, string? Kind = null, int? Progress = null,
        string? App = null, string? Title = null, string? Msg = null) : Parsed;

    /// <summary>
    /// Parses the body after <c>7501;</c>. <paramref name="sequenceBytes"/> is the whole sequence's size; the
    /// emulator hands over the payload alone, so the caller counts the opener and the longest terminator.
    /// </summary>
    public static Parsed? Parse(string body, int sequenceBytes)
    {
        if (sequenceBytes > MaxSequenceBytes) return null;
        if (body.Trim(' ', '\t') == "?") return Query.Instance;

        // Last value wins; every value is checked as it is met, so an over-limit one discards the report
        // even when a later repeat would have been fine.
        string? state = null, id = null, kind = null, progress = null, app = null, title = null, msg = null;
        var hasId = false;
        foreach (var raw in body.Split(':'))
        {
            var eq = raw.IndexOf('=');
            if (eq < 0) continue; // malformed: no '='
            var key = raw[..eq].Trim(' ', '\t');
            var value = raw[(eq + 1)..].Trim(' ', '\t');
            if (key.Length == 0 || !IsKey(key)) continue; // malformed: empty key or outside [a-z]
            if (key.Length > MaxKeyBytes) return null;     // limit
            // Malformed: a byte outside the value set. An id that is malformed still names a record the program
            // meant, so the report is ignored rather than falling back to the root record.
            if (!IsValue(value))
            {
                if (key == "id") return null;
                continue;
            }
            switch (key)
            {
                case "state": state = value; break;
                case "id": id = value; hasId = true; break;
                case "kind": kind = value; break;
                case "progress": progress = value; break;
                case "app":
                    if (value.Length > MaxAppBytes) return null;
                    app = value;
                    break;
                case "title":
                    if (value.Length > MaxTitleEncoded) return null;
                    title = value;
                    break;
                case "msg":
                    if (value.Length > MaxMsgEncoded) return null;
                    msg = value;
                    break;
                default: break; // unknown keys are how the protocol is extended
            }
        }

        if (state is not (Idle or Working or Done or Blocked or Error or Clear)) return null;

        if (hasId)
        {
            if (Encoding.ASCII.GetByteCount(id!) > MaxIdBytes) return null;
            if (!IsId(id!)) return null; // never falls back to the root record
        }

        string? decodedTitle = null, decodedMsg = null;
        if (title is not null && !TryDecodeText(title, MaxTitleDecoded, out decodedTitle)) return null;
        if (msg is not null && !TryDecodeText(msg, MaxMsgDecoded, out decodedMsg)) return null;

        if (state == Clear) return new Report(Clear, hasId ? id : null);

        var k = state == Blocked && kind is Permission or Question or Auth ? kind : null;
        int? pct = state is Working or Blocked && progress is { Length: >= 1 and <= 3 } p && p.All(char.IsAsciiDigit)
                   && int.Parse(p, System.Globalization.CultureInfo.InvariantCulture) is var n && n <= 100
            ? n
            : null;
        var a = app is not null && IsAppName(app) ? app : null;
        return new Report(state, hasId ? id : null, k, pct, a,
            string.IsNullOrEmpty(decodedTitle) ? null : decodedTitle,
            string.IsNullOrEmpty(decodedMsg) ? null : decodedMsg);
    }

    private static bool IsKey(string key)
    {
        foreach (var c in key) if (c is < 'a' or > 'z') return false;
        return true;
    }

    /// <summary><c>[A-Za-z0-9_.,+/=-]*</c></summary>
    private static bool IsValue(string value)
    {
        foreach (var c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ',' or '+' or '/' or '=' or '-')) return false;
        return true;
    }

    private static bool IsSegmentChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or '-';

    /// <summary><c>segment ("/" segment)*</c>, <c>segment := [A-Za-z0-9_.+-]{1,32}</c>, at most 8 deep.</summary>
    internal static bool IsId(string id)
    {
        if (id.Length is 0 or > MaxIdBytes) return false;
        var segments = id.Split('/');
        if (segments.Length > MaxIdDepth) return false;
        foreach (var s in segments)
        {
            if (s.Length is 0 or > MaxSegmentBytes) return false;
            foreach (var c in s) if (!IsSegmentChar(c)) return false;
        }
        return true;
    }

    /// <summary><c>[A-Za-z0-9_.+-]{1,32}</c></summary>
    internal static bool IsAppName(string app)
    {
        if (app.Length is 0 or > MaxAppBytes) return false;
        foreach (var c in app) if (!IsSegmentChar(c)) return false;
        return true;
    }

    /// <summary>
    /// Standard base64 (padding optional) of UTF-8, at most <paramref name="maxDecodedBytes"/> decoded, with no
    /// control character (C0, DEL, C1). False discards the report. The text kept has invisible formatting
    /// disarmed (<see cref="Disarm"/>): everything we show of a record is outside the terminal grid.
    /// </summary>
    internal static bool TryDecodeText(string encoded, int maxDecodedBytes, out string? text)
    {
        text = null;
        if (encoded.Length == 0) { text = ""; return true; }
        // '=' is only padding, and only at the end.
        var trimmed = encoded.TrimEnd('=');
        if (encoded.Length - trimmed.Length > 2 || trimmed.Contains('=')) return false;
        foreach (var c in trimmed)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/')) return false;
        if (trimmed.Length % 4 == 1) return false;
        var padded = trimmed.PadRight(trimmed.Length + (4 - trimmed.Length % 4) % 4, '=');
        byte[] bytes;
        try { bytes = Convert.FromBase64String(padded); }
        catch (FormatException) { return false; }
        if (bytes.Length > maxDecodedBytes) return false;
        string decoded;
        try { decoded = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (ArgumentException) { return false; }
        foreach (var c in decoded)
            if (c is <= '\u001F' or '\u007F' or (>= '\u0080' and <= '\u009F')) return false;
        text = Disarm(decoded);
        return true;
    }

    /// <summary>
    /// Text-direction overrides, embeddings, isolates and marks, and other invisible formatting (zero-width
    /// space, word joiner, BOM, soft hyphen, invisible operators) removed; line and paragraph separators made
    /// spaces. They can make a line read as something else; ZWJ/ZWNJ stay (emoji and scripts need them).
    /// </summary>
    internal static string Disarm(string text)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var drop = OscSignals.IsBidiControl(c) || c is '\u200b' or '\u00ad' or '\ufeff' or '\u180e'
                       || c is >= '\u2060' and <= '\u2064';
            var space = c is '\u2028' or '\u2029';
            if (!drop && !space)
            {
                sb?.Append(c);
                continue;
            }
            sb ??= new StringBuilder(text, 0, i, text.Length);
            if (space) sb.Append(' ');
        }
        return (sb?.ToString() ?? text).Trim();
    }
}

/// <summary>
/// One terminal's set of program-status records (spec "Records and ids", "States", "Limits"): one record per id,
/// each report replacing its record whole; <c>clear</c> removing a record and everything beneath it; at most
/// <see cref="Capacity"/> records, the least recently updated evicted to make room; lifecycle drops on process
/// exit, a new shell prompt and a full reset. NOT thread-safe: the owner (ManagedProcess) holds its activity lock.
///
/// <para>
/// The aliases — <c>OSC 9;4</c>, <c>OSC 1337;BeagleState=</c>, <c>OSC 1337;BeagleStatus=</c> — produce records
/// in this same set (<see cref="ApplyAlias"/>). Because a report replaces its record whole, a mapped alias
/// would wipe the <c>kind</c> and <c>msg</c> of a real report, so once an OSC 7501 report has arrived the
/// aliases stop mapping until the next full reset (the spec's rule for OSC 9;4, applied to all three).
/// </para>
/// </summary>
internal sealed class ProgramStatusSet
{
    /// <summary>The spec's suggested cap (it requires at least 64).</summary>
    public const int Capacity = 256;

    private readonly int _capacity;
    private readonly Dictionary<string, (ProgramStatusRecord Record, long Seq)> _records = new(StringComparer.Ordinal);
    private long _seq;
    private ImmutableList<ProgramStatusView>? _snapshot = ImmutableList<ProgramStatusView>.Empty;

    /// <param name="capacity">Test seam; the spec requires at least 64.</param>
    public ProgramStatusSet(int capacity = Capacity) => _capacity = Math.Max(64, capacity);

    /// <summary>An OSC 7501 report has arrived since the last full reset: the aliases no longer map.</summary>
    public bool AliasesMuted { get; private set; }

    public int Count => _records.Count;

    private static string KeyOf(string? id) => id ?? "";

    /// <summary>Applies an OSC 7501 report. True when the set changed.</summary>
    public bool Apply(ProgramStatusProtocol.Report report, DateTime now)
    {
        AliasesMuted = true;
        return ApplyCore(report, now, ProgramStatusProtocol.SourceOsc7501);
    }

    /// <summary>
    /// Applies a report an alias sequence made. Ignored (false) once a real report has muted them. An alias was
    /// never a whole-record report — <c>9;4</c> says state and progress, <c>BeagleState</c> state and a line — so it
    /// updates what it carries and keeps the root record's other fields (<paramref name="carriesProgress"/>:
    /// whether the sequence speaks to progress; when it does not, a working/blocked root keeps its percentage).
    /// </summary>
    public bool ApplyAlias(ProgramStatusProtocol.Report report, string source, DateTime now, bool carriesProgress)
    {
        if (AliasesMuted) return false;
        if (report.State != ProgramStatusProtocol.Clear && _records.TryGetValue("", out var root))
        {
            var r = root.Record;
            var holds = report.State is ProgramStatusProtocol.Working or ProgramStatusProtocol.Blocked;
            report = report with
            {
                Msg = report.Msg ?? r.Msg,
                Title = report.Title ?? r.Title,
                App = report.App ?? r.App,
                Progress = !holds ? null : carriesProgress ? report.Progress : r.Progress,
            };
        }
        return ApplyCore(report, now, source);
    }

    private bool ApplyCore(ProgramStatusProtocol.Report report, DateTime now, string source)
    {
        if (report.State == ProgramStatusProtocol.Clear) return ClearUnder(report.Id);
        var key = KeyOf(report.Id);
        if (!_records.ContainsKey(key) && _records.Count >= _capacity)
        {
            var oldest = _records.MinBy(kv => kv.Value.Seq).Key;
            _records.Remove(oldest);
        }
        _records[key] = (new ProgramStatusRecord(report.Id, report.State, report.Kind, report.Progress, report.App,
            report.Title, report.Msg, now, source), ++_seq);
        _snapshot = null;
        return true;
    }

    /// <summary>The root record's <c>msg</c> set by <c>BeagleStatus=</c> (see <see cref="ProgramStatusSet"/>). Empty clears it.</summary>
    public bool ApplyStatusAlias(string text, DateTime now)
    {
        if (AliasesMuted) return false;
        var msg = text.Length == 0 ? null : text;
        if (_records.TryGetValue("", out var root))
        {
            var r = root.Record;
            if (r.Msg == msg) return false;
            // An empty status on a record that only ever held a status is that record gone.
            if (msg is null && r.Source == ProgramStatusProtocol.SourceBeagleStatus && r.Title is null)
                return ClearUnder("");
            return ApplyCore(new(r.State, null, r.Kind, r.Progress, r.App, r.Title, msg), now, r.Source);
        }
        return msg is not null && ApplyCore(new(ProgramStatusProtocol.Idle, Msg: msg), now, ProgramStatusProtocol.SourceBeagleStatus);
    }

    /// <summary>
    /// The id of the record an agent's notification or bell makes: one of its own, so that a progress sequence, which speaks
    /// for the root record, neither ends it nor is lost under it.
    /// </summary>
    internal const string NotificationId = "notification";

    /// <summary>
    /// An agent CLI that does not report its state has notified the user or rung the bell: it needs them. Never "done", also
    /// when its words say so: the text is its own, in any language, and a finished turn is the user's move as well. The caller
    /// asks only for an agent that has not reported (<see cref="ClearNotification"/>).
    /// </summary>
    /// <param name="source"><see cref="ProgramStatusProtocol.SourceNotification"/> or <see cref="ProgramStatusProtocol.SourceBell"/>.</param>
    public bool ApplyNotification(string source, string agent, string title, string body, DateTime now)
    {
        // A bell beside a notification has no words of its own: it keeps the notification's.
        if (source == ProgramStatusProtocol.SourceBell && _records.TryGetValue(NotificationId, out var standing))
            (source, title, body) = (standing.Record.Source, standing.Record.Title ?? "", standing.Record.Msg ?? "");
        return ApplyCore(new(ProgramStatusProtocol.Blocked, NotificationId, App: agent, Title: title.Length == 0 ? null : title,
            Msg: body.Length == 0 ? null : body), now, source);
    }

    /// <summary>The agent reports its state itself: what was read from its notification or bell goes. True when there was one.</summary>
    public bool ClearNotification() => RemoveWhere(r => r.Source is ProgramStatusProtocol.SourceNotification or ProgramStatusProtocol.SourceBell);

    /// <summary>Whether a <c>clear</c> of <paramref name="cleared"/> takes the record <paramref name="id"/>.</summary>
    internal static bool IsUnder(string id, string? cleared) =>
        cleared is null || id == cleared || cleared.Length > 0 && id.StartsWith(cleared + "/", StringComparison.Ordinal);

    /// <summary>
    /// <c>clear</c>: the addressed record and every record beneath it; with no id (<paramref name="id"/>
    /// null), every record. The empty string addresses the root record alone.
    /// </summary>
    private bool ClearUnder(string? id)
    {
        if (id is null)
        {
            if (_records.Count == 0) return false;
            _records.Clear();
            _snapshot = null;
            return true;
        }
        var gone = _records.Keys.Where(k => IsUnder(k, id)).ToList();
        foreach (var k in gone) _records.Remove(k);
        if (gone.Count > 0) _snapshot = null;
        return gone.Count > 0;
    }

    /// <summary>
    /// The attached process exited, or a new shell prompt began (OSC 133 A): <c>working</c> and <c>blocked</c>
    /// records MUST go; <c>idle</c> ones go too (the spec's MAY — the program is gone, or the prompt is the one at
    /// rest now). <c>done</c> and <c>error</c> survive both.
    /// </summary>
    public bool DropTransient() => RemoveWhere(r => r.State is ProgramStatusProtocol.Working or ProgramStatusProtocol.Blocked
        or ProgramStatusProtocol.Idle);

    /// <summary>
    /// How long a <c>working</c> record with no new report is believed (<see cref="ExpireStaleWorking"/>). An agent
    /// CLI opens a child record per background shell or subagent it starts and, when the task ends, often never says
    /// so: such records held a terminal at "working" for days. A program whose work really runs this long re-reports.
    /// </summary>
    public static readonly TimeSpan StaleWorkingAge = TimeSpan.FromHours(12);

    /// <summary>
    /// The age bound: removes every <c>working</c> record last reported more than <paramref name="maxAge"/> before
    /// <paramref name="now"/>, except a child whose id <paramref name="vouched"/> names (a task the agent's own hook
    /// last reported still running). <c>blocked</c> is never aged out: a question the user has not answered must not
    /// quietly stop asking. True when any went.
    /// </summary>
    public bool ExpireStaleWorking(DateTime now, TimeSpan maxAge, IReadOnlySet<string>? vouched = null) =>
        RemoveWhere(r => r.State == ProgramStatusProtocol.Working && now - r.UpdatedAt > maxAge
            && !(r.Id is { } id && vouched is not null && vouched.Contains(id)));

    /// <summary>
    /// One task an agent's own hook reported (Claude Code's Stop <c>background_tasks</c>): its id, and whether it is
    /// still running.
    /// </summary>
    internal readonly record struct ReportedTaskState(string? Id, bool Running);

    /// <summary>
    /// Closes the child records an agent opened for background tasks that have ended, by its own hook's account of
    /// them (<paramref name="tasks"/>). Only <c>working</c> / <c>blocked</c> child records whose app is one of
    /// <paramref name="agentApps"/> are touched — the agent's own, never a script's. A record goes when:
    /// <list type="bullet">
    /// <item>the report names its id as ended; or</item>
    /// <item>it is <c>working</c>, the report does not name it, every running task carries an id, and the report proves it speaks the
    ///   records' id space — nothing is running, or a running task's id is a record's id. A report whose ids match
    ///   no record says nothing about the records, and leaves them to <see cref="ExpireStaleWorking"/>.</item>
    /// </list>
    /// True when any went.
    /// </summary>
    public bool CloseEndedTasks(IReadOnlyCollection<ReportedTaskState> tasks, IReadOnlySet<string> agentApps)
    {
        var running = new HashSet<string>(StringComparer.Ordinal);
        var ended = new HashSet<string>(StringComparer.Ordinal);
        var anonymousRunning = false;
        foreach (var t in tasks)
        {
            if (t.Id is not { Length: > 0 } id) { anonymousRunning |= t.Running; continue; }
            (t.Running ? running : ended).Add(id);
        }
        var candidates = _records.Values.Select(v => v.Record)
            .Where(r => r.Id is not null && r.State is ProgramStatusProtocol.Working or ProgramStatusProtocol.Blocked
                        && EffectiveAppOf(r) is { } app && agentApps.Contains(app))
            .ToList();
        if (candidates.Count == 0) return false;
        var speaksOurIds = running.Count == 0 || candidates.Any(r => running.Contains(r.Id!));
        // An unlisted record goes only if it says working: a blocked one may be a question the agent put up as its
        // turn ended, which is not a task and must not vanish with the Stop that follows it.
        var gone = candidates
            .Where(r => !running.Contains(r.Id!) && (ended.Contains(r.Id!)
                || (!anonymousRunning && speaksOurIds && r.State == ProgramStatusProtocol.Working)))
            .Select(r => r.Id!)
            .ToHashSet(StringComparer.Ordinal);
        return gone.Count > 0 && RemoveWhere(r => r.Id is { } id && gone.Contains(id));
    }

    /// <summary>Every record, oldest first: what a live upgrade hands to the next daemon (<see cref="Restore"/>).</summary>
    public List<ProgramStatusRecord> RecordsOldestFirst() =>
        _records.Values.OrderBy(v => v.Seq).Select(v => v.Record).ToList();

    /// <summary>
    /// The adopter's half of a live upgrade: the donor's records, oldest first, replacing whatever is held. Bounded by
    /// this set's capacity (the newest are kept), as if they had been applied in order.
    /// </summary>
    public void Restore(IEnumerable<ProgramStatusRecord> oldestFirst, bool aliasesMuted)
    {
        _records.Clear();
        foreach (var record in oldestFirst)
        {
            if (record is null || string.IsNullOrEmpty(record.State) || string.IsNullOrEmpty(record.Source)) continue;
            var key = KeyOf(record.Id);
            if (!_records.ContainsKey(key) && _records.Count >= _capacity)
                _records.Remove(_records.MinBy(kv => kv.Value.Seq).Key);
            _records[key] = (record, ++_seq);
        }
        AliasesMuted = aliasesMuted;
        _snapshot = null;
    }

    /// <summary>A full reset (RIS): every record goes, and the aliases map again.</summary>
    public bool Reset()
    {
        AliasesMuted = false;
        return ClearUnder(null);
    }

    /// <summary>Removes the records <paramref name="match"/> picks. True when any went.</summary>
    public bool RemoveWhere(Func<ProgramStatusRecord, bool> match)
    {
        var gone = _records.Where(kv => match(kv.Value.Record)).Select(kv => kv.Key).ToList();
        foreach (var k in gone) _records.Remove(k);
        if (gone.Count > 0) _snapshot = null;
        return gone.Count > 0;
    }

    /// <summary>
    /// Every record, root first then by id, with its inherited app. Immutable and replaced only on change, so two
    /// snapshots of an unchanged set are the same object (the activity push compares by reference).
    /// </summary>
    public ImmutableList<ProgramStatusView> Snapshot
    {
        get
        {
            if (_snapshot is { } s) return s;
            var built = _records.Values
                .Select(v => v.Record)
                .OrderBy(r => string.IsNullOrEmpty(r.Id) ? 0 : 1).ThenBy(r => r.Id, StringComparer.Ordinal)
                .Select(r => new ProgramStatusView(r, EffectiveAppOf(r)))
                .ToImmutableList();
            _snapshot = built;
            return built;
        }
    }

    /// <summary>A record's own app, else its nearest ancestor's that has one, else the root's.</summary>
    private string? EffectiveAppOf(ProgramStatusRecord record)
    {
        if (record.App is not null) return record.App;
        var id = record.Id;
        while (id is not null)
        {
            var slash = id.LastIndexOf('/');
            id = slash < 0 ? null : id[..slash];
            if (_records.TryGetValue(KeyOf(id), out var parent) && parent.Record.App is { } app) return app;
        }
        return null;
    }
}

/// <summary>
/// What program-status records mean for the ONE activity vocabulary (<see cref="ActivityClassifier"/>'s
/// needs-input / working / idle), and their place among the other things that say what a terminal is doing.
/// This is the single place that precedence is written:
/// <list type="number">
/// <item>a question the daemon itself is holding open on the terminal (<c>BeginUserWait</c>) — needs-input;</item>
/// <item>the program's own word — the newest of its program-status records (below) and an RPC report
///   (<c>process.reportActivity</c>, fresh until it prints after it or someone presses a key that can answer it);</item>
/// <item>the notification or bell of an agent that reports nothing (<see cref="ProgramStatusSet.ApplyNotification"/>) — needs-input
///   until a key that can answer it, its next output or its first report;</item>
/// <item>the screen classifier.</item>
/// </list>
/// Among the records: any <c>blocked</c> record (root or child — a worker waiting on the user is the user's
/// turn) is needs-input, its <c>kind</c> in the evidence; else any <c>working</c> record is working; these hold
/// until replaced, cleared, or dropped by the lifecycle. <c>idle</c>, <c>done</c> and <c>error</c> are idle — done
/// and error with their message as the result — but only while FRESH (no output after them beyond
/// <c>grace</c>): a <c>done</c> survives the prompt by design, and must not call the next command idle.
/// </summary>
internal static class ProgramStatusActivity
{
    /// <summary>The verdict the records give, and when the record that decided it arrived; null when they say nothing.</summary>
    public static (ActivityClassifier.Verdict Verdict, DateTime At)? Decide(
        IReadOnlyList<ProgramStatusView> records, DateTime? lastOutputAt, TimeSpan grace)
    {
        if (records.Count == 0) return null;
        ProgramStatusView? blocked = null, working = null, result = null;
        foreach (var v in records)
        {
            var r = v.Record;
            switch (r.State)
            {
                case ProgramStatusProtocol.Blocked:
                    if (blocked is null || r.UpdatedAt > blocked.Record.UpdatedAt) blocked = v;
                    break;
                case ProgramStatusProtocol.Working:
                    // The root speaks for the program; a child only when the root says nothing newer.
                    if (working is null || (working.Record.Id is not null && (r.Id is null || r.UpdatedAt > working.Record.UpdatedAt)))
                        working = v;
                    break;
                default:
                    var fresh = lastOutputAt is not { } l || l <= r.UpdatedAt + grace;
                    if (fresh && (result is null || r.UpdatedAt > result.Record.UpdatedAt)) result = v;
                    break;
            }
        }
        if (blocked is not null)
            return (new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, BlockedEvidence(blocked)), blocked.Record.UpdatedAt);
        if (working is not null)
            return (new ActivityClassifier.Verdict(ActivityClassifier.Working, Line(working)), working.Record.UpdatedAt);
        if (result is not null)
            return (new ActivityClassifier.Verdict(ActivityClassifier.Idle, ResultEvidence(result)), result.Record.UpdatedAt);
        return null;
    }

    /// <summary>
    /// What a blocked program waits for, in the words every view shows: the question itself where the record holds one
    /// ("Apply 3 to add?", "Trust this folder?"), else the kind and what the program said ("Permission: npm test"), else
    /// "claude needs your input".
    /// </summary>
    internal static string? BlockedEvidence(ProgramStatusView v)
    {
        var r = v.Record;
        var said = r.Msg ?? r.Title;
        var label = r.Kind switch
        {
            ProgramStatusProtocol.Permission => "Permission",
            ProgramStatusProtocol.Question => "Question",
            ProgramStatusProtocol.Auth => "Sign-in",
            _ => null,
        };
        if (said is not null) return AsQuestion(r.Kind, said) ?? Bound(label is null ? said : $"{label}: {said}");
        var who = v.EffectiveApp;
        return r.Kind switch
        {
            ProgramStatusProtocol.Permission => who is null ? "Needs your permission" : $"{who} needs your permission",
            ProgramStatusProtocol.Question => who is null ? "Has a question" : $"{who} has a question",
            ProgramStatusProtocol.Auth => who is null ? "Needs you to sign in" : $"{who} needs you to sign in",
            _ => who is null ? null : $"{who} needs your input",
        };
    }

    /// <summary>
    /// First words of a permission message that name an act ("trust this folder"), so that it reads as a question once
    /// asked. A word that also starts commands (make, install, find) is not one: "Make test?" would say something else.
    /// </summary>
    private static readonly HashSet<string> Acts = new(StringComparer.OrdinalIgnoreCase)
    {
        "access", "allow", "apply", "approve", "connect", "create", "delete", "edit", "execute", "fetch", "modify",
        "open", "overwrite", "read", "remove", "run", "send", "trust", "use", "write",
    };

    /// <summary>
    /// The record's message as the question it asks; null when it is not one. Only words the program sent are used: a
    /// question keeps its wording, and an act it asks permission for gets a question mark.
    /// </summary>
    private static string? AsQuestion(string? kind, string said)
    {
        if (kind is not (ProgramStatusProtocol.Permission or ProgramStatusProtocol.Question)) return null;
        var text = said.Trim();
        var asks = text.Length > 1 && text.EndsWith('?');
        if (!asks && (kind != ProgramStatusProtocol.Permission || !IsAct(text))) return null;
        var question = char.ToUpperInvariant(text[0]) + (asks ? text[1..^1] : text[1..]);
        // A cut question still ends as one, and shows the cut: what is approved is on the program's own screen.
        const int room = ManagedProcess.MaxReportedEvidenceChars - 1;
        return (question.Length <= room ? question : question[..(room - 1)] + "…") + "?";
    }

    private static bool IsAct(string text)
    {
        var end = text.IndexOf(' ');
        return end > 0 && Acts.Contains(text[..end]) && text[^1] is not ('.' or '!' or ':' or ';' or ',' or '…');
    }

    private static string? Line(ProgramStatusView v) => Bound(v.Record.Msg ?? v.Record.Title ?? v.EffectiveApp);

    /// <summary>A result's line: what it said, "Failed: …" for an error.</summary>
    internal static string? ResultEvidence(ProgramStatusView v)
    {
        var line = Line(v);
        return v.Record.State == ProgramStatusProtocol.Error ? Bound(line is null ? "Failed" : $"Failed: {line}") : line;
    }

    private static string? Bound(string? text) =>
        text is null ? null : text.Length <= ManagedProcess.MaxReportedEvidenceChars ? text : text[..ManagedProcess.MaxReportedEvidenceChars];

    /// <summary>The records on the wire (<c>process.activity</c>, <c>process.listActivity</c>); null when none.</summary>
    internal static object[]? Wire(IReadOnlyList<ProgramStatusView>? records) =>
        records is null || records.Count == 0 ? null : records.Select(WireOf).ToArray();

    /// <summary>One record on the wire: the documented public shape (docs/features/program-status.md).</summary>
    internal static object WireOf(ProgramStatusView v) => new
    {
        id = v.Record.Id,
        state = v.Record.State,
        kind = v.Record.Kind,
        progress = v.Record.Progress,
        app = v.EffectiveApp,
        title = v.Record.Title,
        msg = v.Record.Msg,
        at = new DateTimeOffset(DateTime.SpecifyKind(v.Record.UpdatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        source = v.Record.Source,
    };

    /// <summary>The alias report an <c>OSC 1337;BeagleState=</c> makes: needs-input → blocked, else the same word.</summary>
    internal static ProgramStatusProtocol.Report FromBeagleState(string state, string? evidence) => new(
        state switch
        {
            ActivityClassifier.NeedsInput => ProgramStatusProtocol.Blocked,
            ActivityClassifier.Working => ProgramStatusProtocol.Working,
            _ => ProgramStatusProtocol.Idle,
        },
        Msg: evidence);

    /// <summary>
    /// The alias report an <c>OSC 9;4</c> makes for the root record: 0 clears it, 1 is working at the percentage,
    /// 2 is error, 3 is working indeterminate, 4 (paused) is working at the percentage — the job is still held.
    /// </summary>
    internal static ProgramStatusProtocol.Report FromConEmuProgress(string state, int? percent) => state switch
    {
        "clear" => new(ProgramStatusProtocol.Clear, ""),
        "error" => new(ProgramStatusProtocol.Error),
        "indeterminate" => new(ProgramStatusProtocol.Working),
        _ => new(ProgramStatusProtocol.Working, Progress: percent),
    };
}

/// <summary>
/// The <c>app</c> an agent CLI names itself by in its own OSC 7501 records (<see cref="AgentCatalog.Agent.StatusApps"/>).
/// </summary>
internal static class AgentStatusApps
{
    /// <summary>The app Google Antigravity's CLI (agy) names itself by.</summary>
    internal const string Agy = "antigravity";

    private static readonly Dictionary<string, IReadOnlySet<string>> ClosedByHook = AgentCatalog.All.Where(a => a.HookReportsTasks)
        .ToDictionary(a => a.Program, IReadOnlySet<string> (a) => new HashSet<string>(a.StatusApps, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Agents = new(AgentCatalog.All.SelectMany(a => a.StatusApps), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The apps whose records the hook of <paramref name="agent"/> (<see cref="ClaudeHookScope.Agent"/>) may speak for
    /// (<see cref="ProgramStatusSet.CloseEndedTasks"/>), or null for an agent whose hook reports no tasks.
    /// </summary>
    public static IReadOnlySet<string>? For(string? agent) => agent is null ? null : ClosedByHook.GetValueOrDefault(agent);

    /// <summary>
    /// Whether a record of <paramref name="app"/> (null: it names none) is what <paramref name="agent"/> says of itself. An agent
    /// that has just started may report before it is found (null): then any agent's record is its word.
    /// </summary>
    public static bool IsWordOf(string? agent, string? app) =>
        AgentCatalog.Find(agent) is not { } running ? IsAgents(app)
        : app is null || running.StatusAppUnknown || running.StatusApps.Contains(app, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="app"/> is an agent CLI's own, not a program's that it ran.</summary>
    public static bool IsAgents(string? app) => app is not null && Agents.Contains(app);
}
