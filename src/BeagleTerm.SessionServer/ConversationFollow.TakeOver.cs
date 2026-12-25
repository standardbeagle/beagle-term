using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer;

/// <summary>
/// An agent in another conversation goes on with the work of one that ended (docs/features/process-messaging.md, "Another
/// agent goes on with the work"; modelled in tests/Statewalk/models/checked/questions-taken-over.kdl). That it says so proves
/// nothing, so it gets nothing by saying it: the user gets one card that names both, and only a press on it, which only a
/// window can make, gives what waits to the other agent.
///
/// <para>
/// The card is the whole record: its key names the two processes, its press the decision, and <see cref="Undecided"/> that it is
/// still to be acted on. A daemon that takes over in between finishes it (<see cref="SettleCards"/>).
/// </para>
/// </summary>
internal sealed partial class ConversationFollow
{
    internal const string TakeOverCategory = "beagleterm.take-over";
    internal const string ActGive = "give";
    internal const string ActKeep = "keep";
    /// <summary>The demand of a card nothing has been done about yet: open, or pressed a moment ago.</summary>
    private const string Undecided = "decide";
    private const int NamedQuestions = 8;

    /// <summary>The undecided cards as last seen, by key: one the user took off the list is no longer in the store.</summary>
    private readonly ConcurrentDictionary<string, Post> _cards = new(StringComparer.Ordinal);
    /// <summary>The pairs asked about since this daemon started: the user is asked once. Under <see cref="_run"/>.</summary>
    private readonly HashSet<string> _offered = new(StringComparer.Ordinal);

    /// <param name="Reason">Why the user was not asked; null when the card is there.</param>
    internal sealed record TakeOverReply(Post? Card, string? Reason = null, string? Message = null);

    internal static bool IsTakeOver(Post p) => p.From.ProcessId is null && p.Category == TakeOverCategory;

    private static string CardKey(string from, string to) => $"{TakeOverCategory}.{from}>{to}";

    private static (string From, string To) PairOf(string key)
    {
        var pair = key[(TakeOverCategory.Length + 1)..].Split('>', 2);
        return (pair[0], pair[1]);
    }

    /// <summary>Where a live process was started.</summary>
    internal Func<string, string?> FolderOf { get; set; } = _ => null;

    /// <summary>
    /// The process <paramref name="to"/>, proven by its token, says it goes on with the work of the agent that asked
    /// <paramref name="question"/>: the user is asked whether it gets what waits for that agent. Nothing moves here.
    /// </summary>
    internal TakeOverReply AskToTakeOver(string question, string to)
    {
        static TakeOverReply No(string reason, string message) => new(null, reason, message);
        lock (_run)
        {
            if (_disposed || _frozen || !Settled()) return No("starting", "This host's session server is still taking over its terminals. Ask again in a moment");
            if ((_posts.Get(question) ?? _posts.List(filter: p => p.Round?.RoundId == question).FirstOrDefault())?.From.ProcessId is not { } from)
                return No("not-found", "No such question on this host");
            if (from == to) return No("yours", "That question is yours already");
            if (IsLive(from)) return No("still-runs", "The terminal that asked it still runs. Write to its agent instead");
            if (_rows.Get(from) is not { } ended) return No("nothing-waits", "Nothing is kept for the agent that asked it");
            if (WasResumed(ended)) return No("resumed", "The agent that asked it was resumed. Write to it instead");
            var key = CardKey(from, to);
            if (_posts.List(filter: p => IsTakeOver(p) && p.Key == key).FirstOrDefault() is { } shown && shown is { Demand: Undecided, Pressed: null })
                return new(shown);
            if (Describe(ended, to) is not { } said) return No("nothing-waits", "Nothing waits for the agent that asked it");
            if (_posts.List(filter: p => IsTakeOver(p) && p.Key == key).Count > 0 || _offered.Contains(key))
                return No("asked-before", "The user was asked this before. Do not ask again");
            if (_posts.List(filter: p => IsTakeOver(p) && p.Demand == Undecided && PairOf(p.Key!).To == to).Count > 0)
                return No("one-at-a-time", "The user has not answered your last request yet");
            var (project, name) = ProjectOf(ended.Cwd);
            var card = _posts.Add(new Post("", project, name, "action", "info", TakeOverCategory, key, said.Title, said.Body, null,
                [new PostAction(ActGive, "Give them", "event"), new PostAction(ActKeep, "Do not give them", "event")],
                new PostFrom(null, "BeagleTerm", null), default, default, null, null, Summary: said.Summary, Demand: Undecided));
            _offered.Add(key);
            _cards[key] = card;
            ServerLog.Log($"conversation follow: {to} says it goes on with the work of {from}; the user is asked ({card.Id})");
            return new(card);
        }
    }

    /// <summary>The user pressed a button on a card. True when it was one of these.</summary>
    internal bool CardPressed(Post card)
    {
        if (!IsTakeOver(card)) return false;
        if (card.Demand == Undecided) _cards[card.Key!] = card;
        Schedule();
        return true;
    }

    /// <summary>Whether <paramref name="processId"/> is on a card that waits: the card goes when it ends.</summary>
    private bool OnACard(string processId) => _cards.Keys.Any(k => PairOf(k) is var (from, to) && (from == processId || to == processId));

    private bool WasResumed(AgentConversations.Row ended) => RowsOf(ended.Conversation).Any(r => r.Process != ended.Process && !r.Left && IsLive(r.Process));

    /// <summary>Acts on every card that is not dealt with. Part of a pass, before conversations are followed: a resumed agent comes first.</summary>
    private void SettleCards()
    {
        foreach (var p in _posts.List(filter: p => IsTakeOver(p) && p.Demand == Undecided)) _cards[p.Key!] = p;
        foreach (var seen in _cards.ToList())
            if (Settle(seen.Value)) _cards.TryRemove(seen);
    }

    /// <returns>True when nothing is left to do about the card.</returns>
    private bool Settle(Post seen)
    {
        var (from, to) = PairOf(seen.Key!);
        var card = _posts.Get(seen.Id);
        var ended = _rows.Get(from);
        var other = Plain(ended is null ? null : Called(ended));
        switch ((card ?? seen).Pressed?.ActionId)
        {
            case ActGive:
                // Given before this daemon came, and only the card was left open.
                if (ended is null) { Close(card); return true; }
                if (IsLive(from) || WasResumed(ended))
                {
                    if (!Word(to, seen.Id, $"{other} was resumed before what waited for it could be given to you, so it has it. Write to it instead.")) return Later();
                    NotGiven(card, $"{other} was resumed first, so it has its questions and answers itself.");
                    return true;
                }
                if (!IsLive(to))
                {
                    NotGiven(card, $"{Plain(NameOf(to) ?? "The agent that asked for them")} ended first. What waited for {other} is still kept for it, and you can still answer.");
                    return true;
                }
                if (!Give(ended, to, other)) return Later();
                Close(card);
                return true;

            case ActKeep:
            case null when card is null:
                if (!Word(to, seen.Id, $"The user does not give you what waits for {other}. Do not ask again; go on without it, or ask the user yourself.")) return Later();
                Close(card);
                return true;

            default:
                if (ended is not null && !IsLive(from) && !WasResumed(ended) && IsLive(to))
                {
                    // What waits may have changed: the user answered one of them, or closed it.
                    if (_posts.WaitingOf(from) is null) return Later();
                    if (Describe(ended, to) is { } said)
                    {
                        if (card!.Title != said.Title || card.Body != said.Body) _posts.Update(card.Id, p => p with { Title = said.Title, Summary = said.Summary, Body = said.Body });
                        return false;
                    }
                }
                if (!Word(to, seen.Id, $"Nothing waits for {other} any more, or it was resumed. The user is no longer asked whether you get it.")) return Later();
                _posts.Dismiss([card!.Id], null, reason: "withdrawn");
                return true;
        }

        bool Later()
        {
            LookAgain(RetryAfter);
            return false;
        }
    }

    /// <summary>What waits for an ended agent is the other's now, by the user's word. False: not all of it could be moved; tried again.</summary>
    private bool Give(AgentConversations.Row ended, string to, string other)
    {
        var taker = _rows.Get(to) ?? new AgentConversations.Row(to, "", 0, false, NameOf(to), null, Now);
        if (!Move(ended, taker, $"The user gave you what waited for {other}, an agent that ended.")) return false;
        Resumed?.Invoke(ended.Process, to);
        if (!_mail.LetGo(ended.Process, () => Forget(ended))) return false;
        LetGo?.Invoke(ended.Process);
        ServerLog.Log($"conversation follow: the user gave what waited for {ended.Process} to {to}");
        return true;
    }

    /// <summary>The card stays in the queue as the record of what the user decided, and is no longer acted on.</summary>
    private void Close(Post? card)
    {
        if (card is not null) _posts.Update(card.Id, p => p with { Demand = "ambient" });
    }

    /// <summary>The user said yes and it could not be done: the card says so, unread again.</summary>
    private void NotGiven(Post? card, string why)
    {
        if (card is not null)
            _posts.Update(card.Id, p => p with
            {
                Kind = "update", Demand = "outcome", Title = "The questions were not given", Summary = null, Body = Escaped(why), Actions = [], Pressed = null, Resolved = null,
                ReadAt = null, ClearedAt = null,
            });
    }

    /// <summary>Tells the agent that asked. Once: the message's id is made from the card's. True when there is nobody to tell.</summary>
    private bool Word(string to, string card, string text) =>
        !IsLive(to) || AddressOf(to) is not { } address || Mail("take-over-" + card, to, address, text);

    /// <summary>The card's words, both sides by name; null when nothing waits for the one that ended.</summary>
    private (string Title, string Summary, string Body)? Describe(AgentConversations.Row ended, string to)
    {
        if (_posts.WaitingOf(ended.Process) is not { } waiting) return null;
        var mail = _mail.WaitingFor(ended.Process) ?? 0;
        var answers = Unmailed(ended.Process, waiting).Count(e => e.Type != Dismissed);
        if (!waiting.Any && mail == 0) return null;
        string a = Plain(Called(ended)), b = Plain(NameOf(to) ?? "An agent");
        // Two agents often have one name: then only the terminal tells them apart.
        if (a == b) b = $"{b} in terminal {Plain(AddressOf(to) ?? to)}";
        var open = waiting.Open.Count;
        var title = open == 0 ? $"Give what waits for {a} to {b}?" : $"Give {Count(open, "open question")} of {a} to {b}?";
        var body = new StringBuilder();
        body.Append($"{Escaped(a)} has ended{(ended.Cwd is { } was ? $". It ran in {Escaped(Folder(was))}" : "")}. ");
        body.Append($"{Escaped(b)} says it goes on with that work. It runs in terminal {Escaped(Plain(AddressOf(to) ?? to))}{((_rows.Get(to)?.Cwd ?? FolderOf(to)) is { } here ? $", in {Escaped(Folder(here))}" : "")}.");
        if (open > 0)
        {
            body.Append($"\n\n{Escaped(a)} asked:\n");
            foreach (var p in waiting.Open.Take(NamedQuestions)) body.Append($"\n- {Escaped(Plain(TitleOf(p), 200))}");
            if (open > NamedQuestions) body.Append($"\n- and {open - NamedQuestions} more");
        }
        body.Append($"\n\nIf you give them, {Escaped(b)} gets your answers from then on");
        if (string.Join(" and ", new[] { Count(answers, "answer"), Count(mail, "message") }.OfType<string>()) is { Length: > 0 } unread)
            body.Append($", and {unread} that {Escaped(a)} had not read");
        body.Append($". {Escaped(a)} no longer gets them, also when you resume it. If you do not, nothing changes: you can still answer, and {Escaped(a)} gets it when you resume it.");
        return (title, $"{b} says it goes on with the work of {a}, which has ended.", body.ToString());
    }

    private static string Folder(string path) => Plain(path.Length <= 200 ? path : "…" + path[^199..], 200);

    /// <summary>A name on one line, without what would hide or turn round the words beside it: a program chooses its own.</summary>
    internal static string Plain(string? name, int max = 60)
    {
        var said = new StringBuilder();
        foreach (var rune in (name ?? "").EnumerateRunes())
        {
            var hides = Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator;
            if (!hides) said.Append(rune);
            else if (said.Length > 0 && said[^1] != ' ') said.Append(' ');
        }
        var plain = said.ToString().Trim();
        if (plain.Length > max) plain = plain[..(char.IsHighSurrogate(plain[max - 2]) ? max - 2 : max - 1)] + "…";
        return plain.Length > 0 ? plain : "An agent";
    }

    /// <summary>Text as it is, in markdown: a name or a title never becomes a heading, a link or a list of its own.</summary>
    internal static string Escaped(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c is '\\' or '.' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '<' or '>' or '#' or '+' or '-' or '!' or '|' or '~' or '&' or ':' or '@') escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }
}
