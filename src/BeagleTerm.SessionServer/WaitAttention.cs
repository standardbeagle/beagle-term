namespace BeagleTerm.SessionServer;

/// <summary>
/// Whether a terminal that needs the user still asks for their attention: the user can clear one ask, and can ignore a
/// terminal until they turn it back on. Kept here, by the daemon that owns the terminal, so every window and the phone
/// agree and a reload or a reconnect brings nothing back. It answers, types into and ends nothing, and the terminal's
/// state stays what it is (<c>needs-input</c>): this only says whether to raise it.
///
/// <para><b>An ask</b> is one wait, named by an id (the unix ms it began, never reused). It is the same ask while the
/// terminal keeps waiting and nobody typed a key that can answer it (<see cref="UserDraft.AnswerSeq"/>), whatever is
/// redrawn or reported again. It is another ask when the terminal had stopped waiting for longer than <see cref="Gap"/>,
/// when such a key was typed since, or when the words are other ones: what the program reports is compared with what it
/// reported, what the screen shows with what it showed (a hook's words are not the screen's). While the wait goes on only
/// the letters of the screen's words count, because a clock or a spinner in them changes by itself. A shorter pause (a
/// redraw reads as working for a moment) with the same words is the same ask. Where this cannot tell, it is another ask:
/// showing a cleared one again costs a press, hiding a new one costs the question. So a key typed at a prompt that stays
/// brings a cleared ask back: it looks exactly like a one-key answer followed by the same question.</para>
///
/// <para>A clear names the ask the user was shown. One that lands after the next ask began clears nothing.</para>
/// </summary>
internal sealed class WaitAttention
{
    /// <summary>How long a terminal may stop waiting, unanswered and with the same words, and still be on the same ask.</summary>
    internal static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);

    /// <summary>What a client is told: the ask it waits on (null: it does not wait), whether that one was cleared, and whether the terminal is ignored.</summary>
    internal sealed record View(long? Ask, bool Cleared, bool Ignored)
    {
        /// <summary>The wire's <c>attention</c>.</summary>
        public object Wire() => new { ask = Ask, cleared = Cleared, ignored = Ignored };
    }

    private sealed class Entry
    {
        public bool Ignored;
        /// <summary>The newest id given, so the next is another one even within a millisecond or after the clock went back.</summary>
        public long LastAsk;
        public Episode? Now;
        public bool IsEmpty => !Ignored && Now is null && LastAsk == 0;
    }

    private sealed class Episode
    {
        public required long Ask;
        /// <summary>The words shown for it, without white space.</summary>
        public string Words = "";
        /// <summary>The words the program reported for it itself; null while they were only read off its screen.</summary>
        public string? Reported;
        /// <summary>The letters its screen last showed for it; null while only the program's own words are known.</summary>
        public string? Screen;
        /// <summary>How many keys that can answer it the program had read when it began.</summary>
        public long Answers;
        public bool Cleared;
        /// <summary>When it was first seen not waiting; null while it waits.</summary>
        public DateTime? LeftAt;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Follows one verdict; what to say of the terminal after it (null: it does not wait and is not ignored).</summary>
    internal View? Observe(string processId, ActivityClassifier.Verdict verdict, long answers, DateTime now)
    {
        lock (_lock)
        {
            _entries.TryGetValue(processId, out var entry);
            if (verdict.State != ActivityClassifier.NeedsInput)
            {
                if (entry?.Now is { } left)
                {
                    // Unknown says nothing about whether it still waits: only a state that does ends it.
                    if (verdict.State != ActivityClassifier.Unknown) left.LeftAt ??= now;
                    if (answers > left.Answers || (left.LeftAt is { } at && now - at > Gap)) entry.Now = null;
                }
                return ViewOf(entry);
            }
            entry ??= _entries[processId] = new Entry();
            var words = Squeeze(verdict.Evidence);
            var reported = verdict.ReportedAt is null ? null : words;
            var screen = reported is null ? Letters(words) : null;
            var ask = entry.Now;
            if (ask is null || !Continues(ask, words, reported, screen, answers, now))
                ask = entry.Now = new Episode { Ask = entry.LastAsk = Math.Max(entry.LastAsk + 1, ActivityPublisher.WireMs(now)), Answers = answers };
            ask.Words = Fuller(words, ask.Words);
            ask.Reported = reported ?? ask.Reported;
            ask.Screen = screen is null ? ask.Screen : Fuller(screen, ask.Screen);
            ask.LeftAt = null;
            return ViewOf(entry);
        }
    }

    private static bool Continues(Episode ask, string words, string? reported, string? screen, long answers, DateTime now)
    {
        if (answers > ask.Answers) return false;
        if (reported is not null && ask.Reported is not null && !string.Equals(reported, ask.Reported, StringComparison.Ordinal)) return false;
        if (screen is not null && ask.Screen is not null && !SameWords(screen, ask.Screen)) return false;
        return ask.LeftAt is not { } left || (now - left <= Gap && SameWords(words, ask.Words));
    }

    /// <summary>
    /// The same question read again: equal, or one is the start of the other (a redraw half done). One known by no words
    /// at all is the start of every question, and is none that has some.
    /// </summary>
    private static bool SameWords(string read, string known) =>
        known.Length == 0 ? read.Length == 0
            : read.StartsWith(known, StringComparison.Ordinal) || known.StartsWith(read, StringComparison.Ordinal);

    /// <summary>
    /// What to remember of an ask read again. A redraw half done reads as the question's first words, or as none, and every
    /// question starts with those: kept, they would make the next question pass for this one.
    /// </summary>
    private static string Fuller(string read, string? known) =>
        known is not null && known.StartsWith(read, StringComparison.Ordinal) ? known : read;

    private static string Squeeze(string? words) =>
        words is null ? "" : string.Concat(words.Where(c => !char.IsWhiteSpace(c)));

    private static string Letters(string words) => string.Concat(words.Where(char.IsLetter));

    private static View? ViewOf(Entry? entry)
    {
        if (entry is null) return null;
        var ask = entry.Now is { LeftAt: null } now ? now : null;
        return ask is null && !entry.Ignored ? null : new View(ask?.Ask, ask?.Cleared ?? false, entry.Ignored);
    }

    internal View? Of(string processId)
    {
        lock (_lock) return ViewOf(_entries.GetValueOrDefault(processId));
    }

    /// <summary>The user cleared <paramref name="ask"/>. False when that is not what the terminal waits on now: nothing is cleared.</summary>
    internal bool Clear(string processId, long ask)
    {
        lock (_lock)
        {
            if (_entries.GetValueOrDefault(processId)?.Now is not { } now || now.Ask != ask) return false;
            now.Cleared = true;
            return true;
        }
    }

    /// <summary>The user ignores the terminal, or stops ignoring it: an ask it still waits on then shows again unless it was cleared.</summary>
    internal void Ignore(string processId, bool ignored)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(processId, out var entry)) entry.Ignored = ignored;
            else if (ignored) _entries[processId] = new Entry { Ignored = true };
        }
    }

    /// <summary>Drops the terminals that are gone.</summary>
    internal void Retain(IReadOnlySet<string> live)
    {
        lock (_lock)
            foreach (var id in _entries.Keys.Where(id => !live.Contains(id)).ToList()) _entries.Remove(id);
    }

    /// <summary>
    /// For the daemon that holds the terminal next, after a live upgrade or a crash; null when there is nothing to say.
    /// Keys are counted from the ask, because the next daemon counts from its own zero.
    /// </summary>
    internal LiveUpgrade.HandedWait? Describe(string processId, long answers)
    {
        lock (_lock)
        {
            if (_entries.GetValueOrDefault(processId) is not { IsEmpty: false } entry) return null;
            return new LiveUpgrade.HandedWait
            {
                Ignored = entry.Ignored,
                LastAsk = entry.LastAsk,
                Ask = entry.Now is { } n ? new LiveUpgrade.HandedAsk(n.Ask, n.Words, n.Reported, Math.Max(0, answers - n.Answers), n.Cleared, n.Screen, n.LeftAt) : null,
            };
        }
    }

    /// <summary>The adopter's half. A null <paramref name="handed"/> (an older donor) knows of no clear: what waits shows.</summary>
    internal void Restore(string processId, LiveUpgrade.HandedWait? handed, long answers)
    {
        lock (_lock)
        {
            if (handed is null) { _entries.Remove(processId); return; }
            _entries[processId] = new Entry
            {
                Ignored = handed.Ignored,
                LastAsk = handed.LastAsk,
                Now = handed.Ask is { } a
                    ? new Episode { Ask = a.Ask, Words = a.Words ?? "", Reported = a.Reported, Answers = answers - Math.Max(0, a.AnswersSince), Cleared = a.Cleared, Screen = a.Screen, LeftAt = a.LeftAt }
                    : null,
            };
        }
    }
}
