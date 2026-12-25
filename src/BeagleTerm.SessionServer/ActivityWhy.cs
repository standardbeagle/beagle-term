using System.Globalization;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE answer to "is it stuck, and on what?" for a terminal — the line a hover over its ring or card shows, the
/// Agents view lists and sorts by, and <c>process.listActivity</c> / <c>msg.directory</c> hand to <c>bctl</c> and the
/// MCP tools. Decided here from facts the daemon already holds (the activity verdict, the quiet rule, the agent's own
/// hooks and background work) plus the waits other parts report for the terminal (<see cref="ProcessWaits"/> — a run
/// queued on a shared machine, a lease, a flag for over-use), so every surface says the same thing and none of them
/// joins those facts itself.
///
/// <para>
/// Nothing in the decision is a clock reading. The line names WHEN as a timestamp (<see cref="Why.AgeFrom"/>, in the
/// style <see cref="Why.AgeStyle"/> says), which a window formats at human scale on its own shared tick and
/// <see cref="Why.Text"/> formats for a CLI at the moment it is asked — so the decision is stable while the facts
/// hold and is published once per change, never once a second because a minute went by.
/// </para>
/// <para>
/// <see cref="Why.QuietAfterMs"/> is the threshold past which the time since the last activity is itself the sign
/// that something may be stuck — the window turns its age amber there. It is set only where silence would mean
/// that: a working terminal with nothing reported running, no busy process under it and nothing it waits on. A
/// terminal waiting on a queue, on background work, on the user, or idle is silent by design and gets none.
/// </para>
/// </summary>
internal static class ActivityWhy
{
    // The levels, in the order the Agents view sorts them: what needs the user first, then what may be stuck.
    internal const string NeedsYou = "needs-you";
    internal const string Stuck = "stuck";
    internal const string Waiting = "waiting";
    internal const string Working = "working";
    internal const string Idle = "idle";
    internal const string Unknown = "unknown";

    internal static int RankOf(string level) => level switch
    {
        NeedsYou => 0, Stuck => 1, Waiting => 2, Working => 3, Idle => 4, _ => 5,
    };

    /// <summary>The age is shown after the headline ("Quiet 12m").</summary>
    internal const string AgeAfterHeadline = "headline";
    /// <summary>The age is shown at the end ("· last activity 3m ago").</summary>
    internal const string AgeTrailing = "trailing";
    /// <summary>A sign of life within the quiet threshold: the line ends "active now", and carries no time.</summary>
    internal const string AgeActive = "active";

    /// <summary>The longest question text a line repeats; the rest is the terminal's own to show.</summary>
    internal const int MaxEvidenceChars = 80;

    /// <summary>
    /// One thing a terminal waits on, as the part that knows it reports it (<see cref="ProcessWaits"/>): a display
    /// noun ("build run"), its state (<c>queued</c> | <c>running</c> | <c>held</c>), where (a machine's name), its
    /// place in line, why it waits ("memory full"), and a flag worth saying beside it ("using more than it booked").
    /// All display text, bounded on the way in; never a command line.
    /// </summary>
    /// <para><paramref name="EndsAt"/> / <paramref name="StartsAt"/>: when the reporter's own history says a running one
    /// ends or a queued one starts, and <paramref name="Basis"/> what that rests on ("estimated from 32 earlier runs"). Absent where there
    /// is no history: an estimate is never made up here.</para>
    internal sealed record Wait(string Noun, string State, string? Where = null, int? Position = null, string? Reason = null, string? Flag = null,
        DateTime? EndsAt = null, DateTime? StartsAt = null, string? Basis = null);

    /// <summary>
    /// When what it waits on is expected to move, from the waits' own estimates: <c>starts</c> (the soonest queued run
    /// starts) or <c>ends</c> (the last running run ends), and what that rests on. Text renders it relative to now
    /// ("next run starts in ~15m", "runs done in ~6m"), so it is a time, not a phrase, in the decision.
    /// </summary>
    internal sealed record Estimate(string Kind, DateTime At, string? Basis);

    internal const string EstimateStarts = "starts";
    internal const string EstimateEnds = "ends";

    internal const string Queued = "queued";
    internal const string Running = "running";
    internal const string Held = "held";

    /// <summary>What the decision reads.</summary>
    /// <param name="Verdict">The activity verdict (<see cref="ActivityClassifier"/>), or null when there is none.</param>
    /// <param name="Quiet">The quiet rule's answer (<see cref="ActivityQuiet"/>).</param>
    /// <param name="LastActivityAt">The newest sign of life: output, a hook of its agent's, the report that set its state.</param>
    /// <param name="RunningTool">What its agent's hooks say runs now (a tool's name, a subagent's type), or null.</param>
    /// <param name="ToolCount">How many tool calls its hooks say are running.</param>
    /// <param name="SubagentCount">How many subagents its hooks say are running.</param>
    /// <param name="Suspended">Stopped by job control (Ctrl+Z): waiting to be brought back.</param>
    /// <param name="ChildBusy">A process under it used CPU recently (the quiet rule's sample).</param>
    /// <param name="Waits">What other parts report it waits on.</param>
    /// <param name="Now">The moment of the decision: only to tell "active" (a sign of life within the quiet
    /// threshold) from "silent". Default: never active.</param>
    /// <param name="Agent">An agent CLI runs in it. One the daemon can say nothing about is "No status", never silence:
    /// each view used to fill that gap with its own word (running, idle, not reported yet).</param>
    /// <param name="Asks">What a model read off its screen as a question to the user (<see cref="StateSummary.InferredStatus"/>),
    /// while nothing the program said is newer. A guess: said as one unless the program works, never a level.</param>
    internal sealed record Facts(
        ActivityClassifier.Verdict? Verdict,
        ActivityQuiet.Quiet? Quiet,
        DateTime? LastActivityAt,
        string? RunningTool = null,
        int ToolCount = 0,
        int SubagentCount = 0,
        bool Suspended = false,
        bool ChildBusy = false,
        IReadOnlyList<Wait>? Waits = null,
        DateTime Now = default,
        (int Done, int Total)? Steps = null,
        bool Agent = false,
        string? Asks = null);

    /// <summary>The answer. <see cref="Text"/> renders it the way every surface does.</summary>
    internal sealed record Why(string Level, string Headline, string? Detail, string? AgeStyle, DateTime? AgeFrom, long? QuietAfterMs,
        Estimate? Eta = null)
    {
        /// <summary>The one-line answer at <paramref name="now"/>: "Working · waiting on 2 build runs … · last activity 3m ago".</summary>
        public string Text(DateTime now)
        {
            var head = Headline;
            string? tail = null;
            if (AgeFrom is { } from)
            {
                var age = AgeText(now - from);
                if (AgeStyle == AgeAfterHeadline) head = $"{Headline} {age}";
                else if (AgeStyle == AgeTrailing) tail = age == NowText ? "active now" : $"last activity {age} ago";
            }
            if (AgeStyle == AgeActive) tail = "active now";
            var parts = new List<string>(4) { head };
            if (!string.IsNullOrEmpty(Detail)) parts.Add(Detail!);
            if (EstimateText(Eta, now) is { } eta) parts.Add(eta);
            if (tail is not null) parts.Add(tail);
            return string.Join(" · ", parts);
        }

        /// <summary>The wire shape (<c>process.activity {why}</c>, <c>process.listActivity</c>): times as unix ms.</summary>
        public object Wire(DateTime now) => new
        {
            level = Level,
            rank = RankOf(Level),
            headline = Headline,
            detail = Detail,
            ageStyle = AgeStyle,
            ageFrom = AgeFrom is { } a ? Ms(a) : (long?)null,
            quietAfterMs = QuietAfterMs,
            estimate = Eta is { } e ? new { kind = e.Kind, at = Ms(e.At), basis = e.Basis } : null,
            // The line as it reads at the moment this was produced: for a client that renders no age of its own.
            text = Text(now),
        };
    }

    internal const string NowText = "now";

    /// <summary>The word for an agent whose state nothing has reported and no screen rule reads.</summary>
    internal const string NoStatus = "No status";

    /// <summary>"next run starts in ~15m" / "runs done in ~6m" at <paramref name="now"/>; null once the time has passed
    /// (an estimate that has run out says nothing, rather than "any moment" forever).</summary>
    internal static string? EstimateText(Estimate? eta, DateTime now)
    {
        if (eta is null || eta.At <= now) return null;
        var left = AgeText(eta.At - now);
        if (left == NowText) left = "a moment";
        else left = "~" + left;
        return eta.Kind == EstimateStarts ? $"next run starts in {left}" : $"runs done in {left}";
    }

    /// <summary>The estimate a line carries: the soonest start of a queued wait, else the last end of a running one.</summary>
    internal static Estimate? EstimateOf(IReadOnlyList<Wait> waits)
    {
        if (waits.Where(w => w.State == Queued && w.StartsAt is not null).OrderBy(w => w.StartsAt).FirstOrDefault() is { } q)
            return new Estimate(EstimateStarts, q.StartsAt!.Value, q.Basis);
        // Only when every running wait has an end: one with no history could run past the others.
        var running = waits.Where(w => w.State == Running).ToList();
        if (running.Count > 0 && running.All(w => w.EndsAt is not null) && !waits.Any(w => w.State == Queued))
        {
            var last = running.OrderByDescending(w => w.EndsAt).First();
            return new Estimate(EstimateEnds, last.EndsAt!.Value, last.Basis);
        }
        return null;
    }

    private static string? StepsPhrase((int Done, int Total)? steps) =>
        steps is { } s && s.Total > 0 ? $"{s.Done} of {s.Total} steps" : null;

    /// <summary>
    /// An age at human scale, the buckets every surface uses: under 10 s "now", under a minute in tens of seconds
    /// ("40s"), under an hour in minutes ("3m"), then hours and five-minute steps ("1h 5m"). The window's
    /// <c>formatAge</c> is the same table.
    /// </summary>
    internal static string AgeText(TimeSpan age)
    {
        var s = (long)Math.Max(0, age.TotalSeconds);
        if (s < 10) return NowText;
        if (s < 60) return $"{s / 10 * 10}s";
        var m = s / 60;
        if (m < 60) return $"{m}m";
        var h = m / 60;
        var rest = m % 60 / 5 * 5;
        return rest == 0 ? $"{h}h" : $"{h}h {rest}m";
    }

    /// <summary>
    /// Whether a window told <paramref name="sent"/> still shows what <paramref name="next"/> says: the same decision,
    /// and an age that reads the same at <paramref name="now"/>. The time a working terminal's age is measured from
    /// moves with every byte it writes; resending on each would push a frame a second per busy terminal, so it is
    /// resent only when the shown age would be wrong — at most once per age bucket.
    /// </summary>
    internal static bool SameShown(Why? sent, Why? next, DateTime now)
    {
        if (sent is null || next is null) return sent is null && next is null;
        if (sent with { AgeFrom = null } != next with { AgeFrom = null }) return false;
        if (sent.AgeFrom is not { } a || next.AgeFrom is not { } b) return sent.AgeFrom is null && next.AgeFrom is null;
        return AgeText(now - a) == AgeText(now - b);
    }

    private static long Ms(DateTime at) => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    /// <summary>The decision (see the class remarks). Null when there is nothing to say (a plain shell with no verdict);
    /// an agent always gets an answer, <see cref="NoStatus"/> when its state is not known.</summary>
    internal static Why? Decide(Facts f)
    {
        var v = f.Verdict;
        var waits = f.Waits ?? [];
        var waitPhrase = WaitPhrase(waits);
        var flags = FlagPhrase(waits);
        var anyQueued = waits.Any(w => w.State == Queued);
        var anyOpen = waits.Any(w => w.State is Queued or Running or Held);
        // Active: a sign of life within the quiet threshold. Its age is then "now", sent as no time at all, so output
        // flowing does not move the decision; once it falls silent the time of the last sign is stable and is sent.
        var active = f.Now != default && f.LastActivityAt is { } last && f.Now - last < ActivityQuiet.After;
        var since = active ? null : f.LastActivityAt;
        var trail = active ? AgeActive : AgeTrailing;

        if (v is null || v.State == ActivityClassifier.Unknown)
        {
            // A terminal the classifier says nothing about can still be waiting on something it started.
            var level = anyQueued ? Waiting : anyOpen ? Working : Unknown;
            var asks = AsksPhrase(f.Asks);
            if (f.Agent || (asks is not null && !anyOpen)) return new Why(level, NoStatus, Join(asks, waitPhrase, flags), trail, since, null);
            if (!anyOpen) return null;
            return new Why(level, "Running", Join(asks, waitPhrase, flags), trail, since, null);
        }

        if (v.State == ActivityClassifier.NeedsInput)
        {
            var asked = Bound(v.Evidence) ?? "a question";
            // How long it has waited, when the report that raised it said when; a screen's reading has no such time.
            return new Why(NeedsYou, "Waiting on you", Join(asked, waitPhrase is null ? null : $"also {waitPhrase}", flags), AgeAfterHeadline,
                v.ReportedAt, null);
        }

        if (f.Suspended)
            return new Why(Idle, "Suspended", Join("stopped with Ctrl+Z, waiting to be resumed", flags), trail, since, null);

        if (v.State == ActivityClassifier.Idle)
            return new Why(Idle, "Idle", Join(AsksPhrase(f.Asks), waitPhrase, flags), trail, since, null);

        // Working.
        var steps = StepsPhrase(f.Steps);
        if (waitPhrase is not null)
            // Waiting on a queue or a run is silence by design: never "may be stuck" while it holds.
            // Its age is the last sign of life whatever it is: silence is what waiting looks like, so the moment it
            // goes quiet is no news and is never a frame of its own.
            return new Why(anyQueued ? Waiting : Working, "Working", Join(waitPhrase, BackgroundPhrase(v, f), steps, flags), AgeTrailing, f.LastActivityAt, null,
                EstimateOf(waits));

        if (v.InBackground)
            return new Why(Working, "Working", Join(BackgroundPhrase(v, f) ?? "background work finishing", steps, flags), AgeTrailing, f.LastActivityAt, null);

        if (f.Quiet is { } quiet)
        {
            // Why it is quiet, when its screen says why: the Needs you list shows that question rather than "stuck".
            if (AsksPhrase(f.Asks) is { } asks) return new Why(Stuck, "Quiet", Join(asks, steps, flags), AgeAfterHeadline, quiet.Since, 0);
            var checks = new List<string>(3);
            if (f.ToolCount == 0 && f.SubagentCount == 0) checks.Add("no tools running");
            if (!f.ChildBusy) checks.Add("no busy processes");
            checks.Add("nothing queued");
            return new Why(Stuck, "Quiet", Join($"{string.Join(", ", checks)}, so it may be stuck", steps, flags), AgeAfterHeadline, quiet.Since, 0);
        }

        // Active: what it is doing changes with every tool call and subagent, which is no news.
        if (active) return new Why(Working, "Working", Join(steps, flags), AgeActive, null, null);
        var subagents = f.SubagentCount > 0 ? Count(f.SubagentCount, "subagent") + " running" : null;

        // Silent, with something to show for it: the tool or subagent its hooks say runs, or a busy child.
        string? doing = f.ToolCount > 0 && f.RunningTool is { Length: > 0 } tool ? $"running {Bound(tool, 40)}" : null;
        doing = Join(doing, subagents);
        if (doing is null && f.ChildBusy) doing = "a process under it is busy";
        // Silence past the quiet threshold means something only when nothing else accounts for it.
        long? quietAfter = f.ToolCount == 0 && f.SubagentCount == 0 && !f.ChildBusy
            ? (long)ActivityQuiet.After.TotalMilliseconds : null;
        return new Why(Working, "Working", Join(doing, steps, flags), trail, since, quietAfter);
    }

    /// <summary>The Needs you list shows the same guess, marked; a bare "Idle" beside it contradicted it.</summary>
    private static string? AsksPhrase(string? asks) => Bound(asks) is { } a ? $"may be waiting on you, by its screen: {a}" : null;

    private static string? BackgroundPhrase(ActivityClassifier.Verdict v, Facts f)
    {
        if (v.Background is { Any: true } work) return $"{work.Phrase()} running";
        if (f.SubagentCount > 0) return Count(f.SubagentCount, "subagent") + " running";
        return null;
    }

    /// <summary>
    /// "waiting on 2 build runs queued on build-a (memory full, #4 in line)" — queued first (that is what holds it up),
    /// then what runs, then what it holds. Null when it waits on nothing.
    /// </summary>
    internal static string? WaitPhrase(IReadOnlyList<Wait> waits)
    {
        var waiting = new List<string>(2);
        var holding = new List<string>(1);
        foreach (var state in new[] { Queued, Running, Held })
        {
            var group = waits.Where(w => w.State == state).ToList();
            if (group.Count == 0) continue;
            foreach (var byNoun in group.GroupBy(w => w.Noun, StringComparer.Ordinal))
            {
                var list = byNoun.ToList();
                var where = Where(list);
                var on = where is null ? "" : $" on {where}";
                if (state == Held)
                {
                    holding.Add($"{Count(list.Count, byNoun.Key)}{on}");
                    continue;
                }
                var phrase = $"{Count(list.Count, byNoun.Key)} {state}{on}";
                if (state == Queued)
                {
                    var notes = new List<string>(2);
                    if (list.Select(w => w.Reason).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } reasons)
                        notes.Add(string.Join(", ", reasons.Take(2)));
                    if (list.Where(w => w.Position is > 0).Select(w => w.Position!.Value).DefaultIfEmpty(0).Min() is var pos and > 0)
                        notes.Add($"#{pos.ToString(CultureInfo.InvariantCulture)} in line");
                    if (notes.Count > 0) phrase += $" ({string.Join(", ", notes)})";
                }
                waiting.Add(phrase);
            }
        }
        var parts = new List<string>(2);
        if (waiting.Count > 0) parts.Add("waiting on " + string.Join(" and ", waiting));
        if (holding.Count > 0) parts.Add("holding " + string.Join(" and ", holding));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static string? Where(List<Wait> list)
    {
        var places = list.Select(w => w.Where).Where(w => !string.IsNullOrWhiteSpace(w)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return places.Count switch
        {
            0 => null,
            1 => places[0],
            2 => $"{places[0]} and {places[1]}",
            _ => $"{places.Count} machines",
        };
    }

    private static string? FlagPhrase(IReadOnlyList<Wait> waits)
    {
        var flagged = waits.Where(w => !string.IsNullOrWhiteSpace(w.Flag)).ToList();
        if (flagged.Count == 0) return null;
        var first = flagged[0];
        return flagged.Count == 1 ? $"a {first.Noun} is {first.Flag}" : $"{Count(flagged.Count, first.Noun)} flagged: {first.Flag}";
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {Plural(noun)}";

    private static string Plural(string noun) => noun.EndsWith('s') ? noun : noun + "s";

    private static string? Join(params string?[] parts)
    {
        var kept = parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return kept.Count == 0 ? null : string.Join(" · ", kept);
    }

    /// <summary>Text from a program or a reporter, as one bounded line.</summary>
    internal static string? Bound(string? text, int max = MaxEvidenceChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (line.Length == 0) return null;
        return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
    }
}
