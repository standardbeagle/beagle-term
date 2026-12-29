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

    /// <summary>A card still to be acted on: no bound on the number of notices takes it.</summary>
    internal static bool IsUndecided(Post p) => IsTakeOver(p) && p.Demand == Undecided;
    /// <summary>The user said yes, and the hand-over has begun: its buttons are gone.</summary>
    private static bool IsGiving(Post p) => p is { Demand: Undecided, Pressed.ActionId: ActGive, Actions.Count: 0 };
    /// <summary>It asks the user something; an update nobody has read only informs.</summary>
    private static bool AsksSomething(Post p) => p.Errand is null && (PostStore.StillWaits(p) || InboxRule.AsksToAct(p) || PostAsks.IsReplyable(p));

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
            if (!IsLive(to)) return No("ended", "The terminal that asked for this has ended");
            if (IsLive(from)) return No("still-runs", "The terminal that asked it still runs. Write to its agent instead");
            if (_rows.Get(from) is not { } ended) return No("nothing-waits", "Nothing is kept for the agent that asked it");
            if (WasResumed(ended)) return No("resumed", "The agent that asked it was resumed. Write to it instead");
            var key = CardKey(from, to);
            if (_posts.List(filter: p => IsTakeOver(p) && p.Key == key).FirstOrDefault() is { } shown && shown is { Demand: Undecided, Pressed: null })
                return shown.ClearedAt is null ? new(shown) : No("put-aside", "The user put this request aside without an answer. Go on without it; if they say yes later, a message tells you");
            if (Describe(ended, to) is not { } said) return No("nothing-waits", "Nothing waits for the agent that asked it");
            if (_posts.List(filter: p => IsTakeOver(p) && p.Key == key).Count > 0 || _offered.Contains(key))
                return No("asked-before", "The user was asked this before. Do not ask again");
            if (_posts.List(filter: p => IsTakeOver(p) && p.Demand == Undecided && p.ClearedAt is null && PairOf(p.Key!).To == to).Count > 0)
                return No("one-at-a-time", "The user has not answered your last request yet");
            var (project, name) = ProjectOf(ended.Cwd);
            var (card, _) = _posts.Add(new Post("", project, name, "action", "info", TakeOverCategory, key, said.Title, said.Body, null,
                [new PostAction(ActGive, "Give them", "event"), new PostAction(ActKeep, "Do not give them", "event")],
                new PostFrom(null, "BeagleTerm", null), default, default, null, null, Summary: said.Summary, Demand: Undecided));
            _offered.Add(key);
            _cards[key] = card;
            ServerLog.Log($"conversation follow: {to} says it goes on with the work of {from}; the user is asked ({card.Id})");
            // Either side may have ended while this waited for its turn.
            Schedule();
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

    /// <summary>A notice changed or went: a card was put aside or cleared, or what one lists is no longer so.</summary>
    private void NoticeChanged(Post post)
    {
        if (IsUndecided(post) ? post.ClearedAt is not null : post.From.ProcessId is { } asker && OnACard(asker)) Schedule();
    }

    /// <summary>Whether <paramref name="processId"/> is on a card that waits: the card goes when it ends.</summary>
    private bool OnACard(string processId) => _cards.Keys.Any(k => PairOf(k) is var (from, to) && (from == processId || to == processId));

    private bool WasResumed(AgentConversations.Row ended) => RowsOf(ended.Conversation).Any(r => r.Process != ended.Process && !r.Left && IsLive(r.Process));

    /// <summary>Acts on every card that is not dealt with. Part of a pass, before conversations are followed: a resumed agent comes first.</summary>
    private void SettleCards()
    {
        foreach (var p in _posts.List(filter: p => IsTakeOver(p) && p.Demand == Undecided)) _cards[p.Key!] = p;
        foreach (var seen in _cards.ToList())
            if (Settle(seen.Value)) _cards.TryRemove(seen.Key, out _);
    }

    /// <returns>True when nothing is left to do about the card.</returns>
    private bool Settle(Post seen)
    {
        var (from, to) = PairOf(seen.Key!);
        var card = _posts.Get(seen.Id);
        var ended = _rows.Get(from);
        var waits = ended is not null && !IsLive(from) && !WasResumed(ended);
        var first = Named(ended is null ? null : Called(ended));
        if (IsGiving(card ?? seen)) return Finish();
        switch ((card ?? seen).Pressed?.ActionId)
        {
            case ActGive when waits && IsLive(to):
                // On record before anything moves, and with no button left: from here on it is only finished, never decided again.
                var given = Describe(ended!, to);
                var giving = (card ?? seen) with { Kind = "update", Actions = [], Title = $"Giving what waits for {first} to {Named(NameOf(to))}", Summary = null, Body = given?.Asked };
                if (card is not null) _posts.Update(card.Id, p => p with { Kind = giving.Kind, Actions = giving.Actions, Title = giving.Title, Summary = null, Body = giving.Body });
                // Kept here too: cleared while mail is still being read, the yes stands.
                _cards[seen.Key!] = giving;
                return Finish();

            case ActGive:
                var why = !IsLive(to) ? "The agent that asked for it ended first. It is still kept for the agent that had it, and you can still answer."
                    : "The agent it waited for was resumed first, or nothing waited for it any more.";
                if (!Word(to, seen.Id, "The user gave you what waited for the agent you asked about, but that agent had been resumed by then, or nothing " +
                    "waited any more. You have nothing of it. Write to that agent instead.")) return Later();
                NotGiven("The questions were not given", why);
                return true;

            case ActKeep:
            case null when card is null:
                if (!Word(to, seen.Id, $"The user does not give you what waits for {first}. Do not ask again; go on without it, or ask the user yourself.")) return Later();
                if (card is not null)
                    _posts.Update(card.Id, p => p with { Kind = "update", Demand = "ambient", Actions = [], Title = $"What waits for {first} stays with it", Summary = null });
                return true;

            default:
                if (waits && IsLive(to))
                {
                    // Put aside is not decided: the card can still be pressed, and the agent does not wait for it.
                    if (card!.ClearedAt is not null && !Word(to, seen.Id + "-aside",
                        "The user put your request aside without an answer. You have nothing of it so far: go on without it. If they say yes later, a message tells you.")) return Later();
                    if (_posts.WaitingOf(from) is null) return Later();
                    // What waits may have changed: the user answered one of them, or dismissed it.
                    if (Describe(ended!, to) is { } said)
                    {
                        if (card.Title != said.Title || card.Body != said.Body)
                            _posts.Update(card.Id, p => p.Pressed is null ? p with { Title = said.Title, Summary = said.Summary, Body = said.Body } : null);
                        return false;
                    }
                }
                if (!Word(to, seen.Id, $"Nothing waits for {first} any more, or it was resumed. The user is no longer asked whether you get it.")) return Later();
                _posts.Dismiss([card!.Id], null, reason: "withdrawn");
                return true;
        }

        // Moves what is left. Never decides, and never looks at the card anew: it cannot come back here.
        bool Finish()
        {
            // Decided, and some of it may have moved: it is only finished. Its row goes with the last of it (Forget), so where that is
            // gone, a daemon before this one had got that far.
            if (waits && IsLive(to) && !Give(ended!, to, first, seen.Id)) return Later();
            if (ended is null || waits && IsLive(to))
            {
                if (card is not null)
                    _posts.Update(card.Id, p => p with { Demand = "ambient", Title = ended is null ? $"What waited was given to {Named(NameOf(to))}" : $"{Named(NameOf(to))} has what waited for {first}" });
                return true;
            }
            // Either side went before all of it had moved. The rest is where it was, and nobody is left to believe otherwise.
            if (!Word(to, seen.Id + "-stopped", $"Not all of what the user gave you could be moved: {first} was resumed first. What had not moved by then is still its own, " +
                "and the answers to those questions go to it, also where you were told that they come to you. Write to that agent.")) return Later();
            NotGiven("Not everything was given", IsLive(to) ? $"{first} was resumed before all of it had moved. What had not moved by then is still its own."
                : $"The agent that asked for it ended before all of it had moved. What had not moved by then is still kept for {first}.");
            return true;
        }

        // Said although the card was put aside: the user believes that it was done.
        void NotGiven(string title, string why)
        {
            if (card is not null)
                _posts.Update(card.Id, p => p with
                {
                    Kind = "update", Demand = "outcome", Title = title, Summary = null, Body = Escaped(why), Actions = [], Pressed = null,
                    Resolved = null, ReadAt = null, ClearedAt = null, SnoozedUntil = null,
                });
        }

        bool Later()
        {
            LookAgain(RetryAfter);
            return false;
        }
    }

    /// <summary>What waits for an ended agent is the other's now, by the user's word. False: not all of it could be moved; tried again.</summary>
    private bool Give(AgentConversations.Row ended, string to, string first, string card)
    {
        var taker = _rows.Get(to) ?? new AgentConversations.Row(to, "", 0, false, NameOf(to), null, Now);
        if (!Move(ended, taker, new($"The user gave you what waited for {first}, an agent that ended.", "take-over-" + card))) return false;
        // The Inbox no longer says that it waits for somebody to resume that conversation.
        Say(ended.Conversation, null, handsOn: false, second: null);
        Resumed?.Invoke(ended.Process, to);
        if (!_mail.LetGo(ended.Process, () => Forget(ended))) return false;
        LetGo?.Invoke(ended.Process);
        ServerLog.Log($"conversation follow: the user gave what waited for {ended.Process} to {to}");
        return true;
    }

    /// <summary>Tells the agent that asked. Once: the message's id is made from the card's. True when there is nobody to tell.</summary>
    private bool Word(string to, string card, string text) =>
        !IsLive(to) || AddressOf(to) is not { } address || Mail("take-over-" + card, to, address, text);

    /// <summary>The card's words, both sides by name; null when nothing waits for the one that ended.</summary>
    private (string Title, string Summary, string Body, string? Asked)? Describe(AgentConversations.Row ended, string to)
    {
        if (_posts.WaitingOf(ended.Process) is not { } waiting) return null;
        var mail = MailToRead(ended.Process, waiting) ?? 0;
        var answers = Unmailed(ended.Process, waiting).Count(e => e.Type != Dismissed);
        var open = waiting.Open.Where(AsksSomething).ToList();
        if (open.Count + answers + mail == 0) return null;
        string a = Named(Called(ended)), b = Named(NameOf(to)), at = Plain(AddressOf(to) ?? to);
        // The terminal always: two agents often have one name, and a program chooses its own.
        var title = $"Give {(open.Count == 0 ? $"what waits for {a}" : $"{Count(open.Count, "open question")} of {a}")} to {b} (terminal {at})?";
        string? asked = null;
        if (open.Count > 0)
        {
            asked = string.Concat(open.Take(NamedQuestions).Select(p => $"\n- {Escaped(Plain(TitleOf(p), 200))}")).TrimStart('\n');
            if (open.Count > NamedQuestions) asked += $"\n- and {open.Count - NamedQuestions} more";
        }
        string A = Escaped(a), B = Escaped(b);
        var body = new StringBuilder();
        body.Append($"{A} has ended{(ended.Cwd is { } was ? $". It ran in {Escaped(Folder(was))}" : "")}. ");
        body.Append($"{B} is another agent, in a conversation of its own. It says that it goes on with that work. It runs in terminal {Escaped(at)}");
        body.Append($"{((_rows.Get(to)?.Cwd ?? FolderOf(to)) is { } here ? $", in {Escaped(Folder(here))}" : "")}.");
        if (asked is not null) body.Append($"\n\n{A} asked:\n\n{asked}");
        body.Append($"\n\nIf you give them, {B} gets everything that waits for {A}: your answers from then on");
        if (string.Join(" and ", new[] { Count(answers, "answer"), Count(mail, "message") }.OfType<string>()) is { Length: > 0 } unread)
            body.Append($", and {unread} that {A} had not read");
        body.Append($". {A} no longer gets them, also when you resume it. If you do not, nothing changes: you can still answer, and {A} gets it when you resume it.");
        return (title, $"{b} says it goes on with the work of {a}, which has ended.", body.ToString(), asked);
    }

    /// <summary>A name as one is quoted: what a program calls itself cannot run on into the sentence.</summary>
    private static string Named(string? name) => $"\u201C{Plain(name).Replace('\u201C', '\'').Replace('\u201D', '\'').Replace('"', '\'')}\u201D";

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
