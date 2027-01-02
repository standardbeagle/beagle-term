using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using Account = BeagleTerm.Capabilities.AccountOutlook;

namespace BeagleTerm.SessionServer.Capabilities.AccountOutlook;

/// <summary>One answer of ai-usage. <paramref name="TurnedAway"/>: a provider said it is asked too often.</summary>
/// <param name="Uses">What this host may use of each account, by the id it is shown with.</param>
internal sealed record AccountReading(long At, IReadOnlyList<Account> Accounts, bool TurnedAway, IReadOnlyDictionary<string, AccountUse> Uses);

/// <summary>What only this daemon needs to know of an account; the answer to a client does not hold it.</summary>
/// <param name="Here">This host is signed in to it. True too when ai-usage does not say which host it runs on.</param>
/// <param name="CapPct">How much of its week agents may use, where the user set that.</param>
/// <param name="Now">Work goes on on it, so its pace is measured. One that rests has none.</param>
internal sealed record AccountUse(bool Here, double? CapPct, bool Now);

/// <summary>All accounts of one agent that this host may use, taken together, are used up before any of them refills.</summary>
/// <param name="Names">Their names as anyone may see them.</param>
/// <param name="LastsUntil">When, at the slower pace measured; null: nothing is left now.</param>
/// <param name="RefillsAt">When the first of them can be used again; null when that is not known.</param>
internal sealed record AccountShortage(IReadOnlyList<string> Names, DateTimeOffset? LastsUntil, DateTimeOffset? RefillsAt);

/// <summary>The capability's decisions, as pure functions.</summary>
internal static partial class AccountOutlookRules
{
    internal const int MaxAccounts = 200, MaxLimits = 20, MaxTextChars = 200;
    /// <summary>How long a reading is used before a new one is made.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(40);
    /// <summary>The limit an account's pace is measured on: ai-usage's <c>emptyAt</c> is always of it.</summary>
    internal const string Week = "week";
    /// <summary>The limits that are always of the whole account.</summary>
    private static readonly string[] OfTheWhole = ["5h", Week];
    /// <summary>Made anew by every daemon: with a fixed way from id to answer, a guessed address could be tried out.</summary>
    private static readonly byte[] IdKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>How long to leave the providers alone after this many reads in a row that failed or were turned away.</summary>
    internal static TimeSpan PauseAfter(int failures) =>
        failures >= 3 ? MaxWait : Fresh * (1 << Math.Max(0, failures));

    /// <summary>
    /// From when on figures are old. A reading may be <see cref="Fresh"/> old when it is taken and is then used until the next,
    /// so an account that was read is not old because another provider made this host wait.
    /// </summary>
    internal static TimeSpan OldAfter(int failures) => PauseAfter(failures) + 2 * Fresh;

    /// <summary>The accounts of <c>ai-usage --json</c>, every one it lists; null when it is not that.</summary>
    internal static AccountReading? Parse(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (Get(root, "accounts", JsonValueKind.Array) is not { } list || Time(root, "at") is not { } at) return null;
            // Nothing read is not the same as nobody signed in. What went wrong can name machines, so it is not passed on.
            if (list.GetArrayLength() == 0 && Get(root, "hostErrors", JsonValueKind.Array) is { } errors && errors.GetArrayLength() > 0) return null;
            var accounts = new List<Account>();
            var uses = new Dictionary<string, AccountUse>(StringComparer.Ordinal);
            var here = Text(root, "here");
            var turnedAway = false;
            foreach (var a in list.EnumerateArray())
            {
                if (Text(a, "tool") is not { } tool || Text(a, "id") is not { } id) continue;
                turnedAway |= Get(a, "error", JsonValueKind.String)?.GetRawText().Contains("HTTP 429", StringComparison.Ordinal) == true;
                if (accounts.Count >= MaxAccounts || !uses.TryAdd(Opaque(id), UseOf(a, here, at))) continue;
                accounts.Add(Read(a, id, tool, at));
            }
            return new(at, accounts, turnedAway, uses);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A host has its default sign-in under its own name and every further one as "<c>host acct:name</c>"; its Windows side is another place.</summary>
    private static AccountUse UseOf(JsonElement a, string? here, long at)
    {
        var ends = Get(a, "loginEnds", JsonValueKind.Object);
        bool IsHere(string place) => (place == here || place.StartsWith(here + " acct:", StringComparison.Ordinal))
            && !(ends is { } e && Time(e, place) <= at);
        return new(here is null || Get(a, "hosts", JsonValueKind.Array) is { } hosts
                && hosts.EnumerateArray().Any(h => Text(h) is { } place && IsHere(place)),
            Number(a, "capPct"), Get(a, "use", JsonValueKind.Object) is { } use && Get(use, "now", JsonValueKind.True) is not null);
    }

    private static Account Read(JsonElement a, string id, string tool, long at)
    {
        var name = Text(a, "label") ?? "";
        // "away": it could not be read now, and its windows hold what was last read, without saying which are of one model.
        var away = Get(a, "away", JsonValueKind.Object);
        var limits = new List<AccountLimit>();
        if (Get(a, "windows", JsonValueKind.Array) is { } ws)
            foreach (var w in ws.EnumerateArray().Take(MaxLimits))
                if (Text(w, "name") is { } n && Number(w, "usedPct") is { } used)
                    limits.Add(new(n, Math.Clamp(100 - used, 0, 100), Time(w, "resetsAt"), Get(w, "scope", JsonValueKind.String) is not null ? true : away is null ? false : null));

        var asOf = away is { } last ? Time(last, "readAt") : at;
        if (limits.Count == 0) return new(id, tool, name, AccountOutlookStates.Unknown, null, null, null, null, null, []);

        // The week may end before the limit that has least left now, or after it: it is measured against its own refill.
        long? from = null, until = null;
        if (away is null && limits.Find(l => l.Name == Week && l.OneModel != true) is { LeftPct: > 0 } week && Get(a, "use", JsonValueKind.Object) is { } use && Get(use, "emptyAt", JsonValueKind.Object) is { } empty
            && Time(empty, "from") is { } f && (week.RefillsAt is not { } refill || f < refill))
            (from, until) = (f, Time(empty, "to"));
        var first = EndsFirst(limits, at);
        return new(id, tool, name, away is null ? AccountOutlookStates.Ok : AccountOutlookStates.Old, asOf, first.LeftPct, first.RefillsAt,
            from, until, limits, from is null ? null : Week);
    }

    /// <summary>
    /// The limit that stops the account first. One on a single model's share does not stop it, so it counts only when there is
    /// no other; where that is not known, only those that are always of the whole account count. One that has started anew
    /// since it was read says nothing any more, unless all have.
    /// </summary>
    internal static AccountLimit EndsFirst(IReadOnlyList<AccountLimit> limits, long now)
    {
        var whole = limits.Where(l => l.OneModel != true).ToList();
        if (whole.FindAll(l => l.OneModel == false || OfTheWhole.Contains(l.Name)) is { Count: > 0 } sure) whole = sure;
        IReadOnlyList<AccountLimit> pool = whole.Count > 0 ? whole : limits;
        var current = pool.Where(l => l.RefillsAt is not { } refill || refill > now).ToList();
        return (current.Count > 0 ? current : pool).OrderBy(l => l.LeftPct).ThenBy(l => l.RefillsAt ?? long.MaxValue).First();
    }

    /// <summary>
    /// The accounts as anyone may see them. ai-usage's id holds the provider's number of the account and its label is mostly an
    /// email address: the answer has an id that says neither, and the name before the @. Two of one provider with the same
    /// name are told apart by whose address it is, and where that does not help by a number.
    /// </summary>
    internal static IReadOnlyList<Account> Shown(IReadOnlyList<Account> accounts, long now, long oldBefore)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var same in accounts.GroupBy(a => (a.Provider, Name: Short(a))))
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var a in same.OrderBy(a => a.Id, StringComparer.Ordinal))
            {
                var name = same.Count() > 1 && Whose(a.Name) is { } whose ? $"{same.Key.Name} ({whose})" : same.Key.Name;
                var shown = name;
                for (var i = 2; !used.Add(shown); i++) shown = $"{name} {i}";
                names[a.Id] = shown;
            }
        }
        return [.. accounts.Select(a =>
        {
            var over = a.EmptyUntil <= now || a.Limits.Any(l => l.Name == a.EmptyLimit && l.RefillsAt <= now);
            var seen = a.AsOf < oldBefore ? AsOld(a) : over ? WithoutEnd(a) : a;
            var first = a.Limits.Count > 0 ? EndsFirst(a.Limits, now) : null;
            return seen with { Id = Opaque(a.Id), Name = names[a.Id], Whose = Whose(a.Name), Identity = Identity(a.Id), LeftPct = first?.LeftPct, RefillsAt = first?.RefillsAt };
        })];
    }

    /// <summary>
    /// A sign-in without an address has the start of the account's number as its label, which is no name. An id can also be made from the address or
    /// the name itself (agy, opencode), so being the start of the id does not show that it is a number.
    /// </summary>
    private static string Short(Account a) =>
        a.Name.Split('@')[0].Trim() is { Length: > 0 } name && (a.Name.Contains('@') || !(AccountNumber().IsMatch(name) && a.Id.StartsWith($"{a.Provider}:{name}", StringComparison.Ordinal)))
            ? name : "no name";

    [GeneratedRegex("^[0-9a-fA-F][0-9a-fA-F-]{7,}$")]
    private static partial Regex AccountNumber();

    private static string? Whose(string label) =>
        label.Split('@') is [_, var domain, ..] && domain.Split('.')[0].Trim() is { Length: > 0 } whose ? whose : null;

    private static string Opaque(string id) => Convert.ToHexStringLower(HMACSHA256.HashData(IdKey, Encoding.UTF8.GetBytes(id)))[..16];

    /// <summary>
    /// What every daemon says of the same account, so that a window can tell it is one. Anyone may try ids out on it, so it is made
    /// only from what cannot be guessed: the provider's random number of the account, or the fingerprint of a key that stays
    /// (opencode). An address or a name can be guessed, and a sign-in's token is another one tomorrow and on the next computer.
    /// </summary>
    internal static string? Identity(string id) => IdThatLasts().IsMatch(id)
        ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("beagleterm account " + id)))[..32] : null;

    [GeneratedRegex(@"^(?:[a-z-]+:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|opencode:[^:@]+:[0-9a-f]{12})\z")]
    private static partial Regex IdThatLasts();

    /// <summary>
    /// <paramref name="now"/> with what <paramref name="before"/> knew where it says nothing: an account without figures keeps
    /// the last ones, and one that is not listed any more stays with them, unless the same name of the same provider came back
    /// under another id. One whose id was made from its token does not stay: the next token gives it another id, and ai-usage
    /// itself remembers those that last. What this daemon read itself is kept before ai-usage's memory of the same reading,
    /// which has lost what each limit is of.
    /// </summary>
    internal static IReadOnlyList<Account> Keep(IReadOnlyList<Account> before, IReadOnlyList<Account> now)
    {
        var had = before.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var kept = now.Select(a => a.State != AccountOutlookStates.Ok && had.TryGetValue(a.Id, out var last) && last.LeftPct is not null
            && (a.LeftPct is null || a.AsOf is null || a.AsOf <= last.AsOf) ? AsOld(last) with { Name = a.Name.Length > 0 ? a.Name : last.Name } : a).ToList();
        kept.AddRange(before.Where(b => b.LeftPct is not null && !IdOfAToken().IsMatch(b.Id) && now.All(a => a.Id != b.Id && (a.Provider != b.Provider || a.Name != b.Name))).Select(AsOld));
        return kept.Count > MaxAccounts ? kept[..MaxAccounts] : kept;
    }

    /// <summary>The account as last known: how long it would have lasted is not said of old figures.</summary>
    internal static Account AsOld(Account a) => a.State == AccountOutlookStates.Ok
        ? WithoutEnd(a) with { State = AccountOutlookStates.Old } : a;

    /// <summary>
    /// Whether <paramref name="provider"/>'s accounts on this host are used up before one of them refills, all of them together: what
    /// is left of each, up to the user's cap, is spent at the slower pace measured on those in use. One that lasts by itself is enough
    /// for no. Accounts of other hosts and those that could not be read now do not count, and not known is no: most hosts cannot tell.
    /// </summary>
    /// <param name="shown">The accounts as <see cref="Shown"/> gives them.</param>
    internal static AccountShortage? ShortageOf(IReadOnlyList<Account> shown, IReadOnlyDictionary<string, AccountUse> uses, string provider, long now)
    {
        var names = new List<string>();
        double left = 0, perMs = 0;
        long readAt = 0;
        long? weekRefills = null, opens = null;
        bool anyOpen = false, lasts = false;
        foreach (var a in shown)
        {
            if (a.Provider != provider || a is not { State: AccountOutlookStates.Ok, LeftPct: { } leftNow, AsOf: { } asOf }) continue;
            if (!uses.TryGetValue(a.Id, out var use) || !use.Here) continue;
            var week = a.Limits.FirstOrDefault(l => l.Name == Week && l.OneModel != true);
            // It started anew since it was read.
            if (week?.RefillsAt <= now) return null;
            var its = week is null ? leftNow : week.LeftPct - (100 - (use.CapPct ?? 100));
            var usedUp = its < 1;
            names.Add(a.Name);
            readAt = Math.Max(readAt, asOf);
            weekRefills = Earlier(weekRefills, week is null ? a.RefillsAt : week.RefillsAt);
            opens = Earlier(opens, usedUp && week is not null ? week.RefillsAt : a.RefillsAt);
            anyOpen |= !usedUp && leftNow >= 1;
            if (usedUp) continue;
            left += its;
            if (a.EmptyUntil is { } until) perMs += its / Math.Max(1, until - asOf);
            else lasts |= use.Now;
        }
        if (names.Count == 0) return null;
        if (!anyOpen) return new(names, null, At(opens));
        if (lasts || perMs <= 0) return null;
        var end = readAt + (long)Math.Round(left / perMs);
        return weekRefills <= end ? null : new(names, At(end), At(weekRefills));
    }

    private static long? Earlier(long? a, long? b) => a is null || b < a ? b : a;

    private static DateTimeOffset? At(long? ms) => ms is { } m ? DateTimeOffset.FromUnixTimeMilliseconds(m) : null;

    private static Account WithoutEnd(Account a) => a with { EmptyFrom = null, EmptyUntil = null, EmptyLimit = null };

    [GeneratedRegex("^[a-z]+:[0-9a-f]{12}$")]
    private static partial Regex IdOfAToken();

    private static JsonElement? Get(JsonElement e, string name, JsonValueKind kind) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == kind ? v : null;

    /// <summary>Null too for a string that is no text: half of a character pair is valid JSON, and one such row must not lose the others.</summary>
    private static string? Text(JsonElement e, string name) => Get(e, name, JsonValueKind.String) is { } v ? Text(v) : null;

    private static string? Text(JsonElement e)
    {
        try { return e.ValueKind == JsonValueKind.String && e.GetString() is { } s ? s.Length > MaxTextChars ? s[..MaxTextChars] : s : null; }
        catch (InvalidOperationException) { return null; }
    }

    private static double? Number(JsonElement e, string name) =>
        Get(e, name, JsonValueKind.Number) is { } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static long? Time(JsonElement e, string name) => Number(e, name) is { } ms and > 0 and < 1e14 ? (long)ms : null;
}
