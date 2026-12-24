using System.Text.Json;
using BeagleTerm.Capabilities;
using Account = BeagleTerm.Capabilities.AccountOutlook;

namespace BeagleTerm.SessionServer.Capabilities.AccountOutlook;

/// <summary>One answer of ai-usage. <paramref name="TurnedAway"/>: a provider said it is asked too often.</summary>
internal sealed record AccountReading(long At, IReadOnlyList<Account> Accounts, bool TurnedAway);

/// <summary>The capability's decisions, as pure functions.</summary>
internal static class AccountOutlookRules
{
    internal const int MaxAccounts = 200, MaxLimits = 20, MaxTextChars = 200;
    /// <summary>How long a reading is used before a new one is made.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(40);
    /// <summary>A reading may be <see cref="Fresh"/> old when it is taken and is used that long again; past this it is old.</summary>
    internal static readonly TimeSpan OldAfter = 3 * Fresh;

    /// <summary>How long to leave the providers alone after this many reads in a row that failed or were turned away.</summary>
    internal static TimeSpan Wait(int failures) =>
        failures >= 3 ? MaxWait : Fresh * (1 << Math.Max(0, failures));

    /// <summary>The accounts of <c>ai-usage --json</c>, every one it lists; null when it is not that.</summary>
    internal static AccountReading? Parse(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (Get(root, "accounts", JsonValueKind.Array) is not { } list || Time(root, "at") is not { } at) return null;
            var accounts = new List<Account>();
            var turnedAway = false;
            foreach (var a in list.EnumerateArray())
            {
                if (Text(a, "tool") is not { } tool || Text(a, "id") is not { } id) continue;
                turnedAway |= Text(a, "error")?.Contains("HTTP 429", StringComparison.Ordinal) == true;
                if (accounts.Count < MaxAccounts && accounts.All(x => x.Id != id)) accounts.Add(Read(a, id, tool, at));
            }
            return new(at, accounts, turnedAway);
        }
        catch (JsonException) { return null; }
    }

    private static Account Read(JsonElement a, string id, string tool, long at)
    {
        var name = Text(a, "label") is { Length: > 0 } label ? label : id;
        var windows = new List<(AccountLimit Limit, bool Scoped)>();
        if (Get(a, "windows", JsonValueKind.Array) is { } ws)
            foreach (var w in ws.EnumerateArray().Take(MaxLimits))
                if (Text(w, "name") is { } n && Number(w, "usedPct") is { } used)
                    windows.Add((new(n, Math.Clamp(100 - used, 0, 100), Time(w, "resetsAt")), Text(w, "scope") is not null));

        // "away": it could not be read now, and its windows hold what was last read.
        var away = Get(a, "away", JsonValueKind.Object);
        var asOf = away is { } last ? Time(last, "readAt") : at;
        if (windows.Count == 0) return new(id, tool, name, AccountOutlookStates.Unknown, null, null, null, null, null, []);

        // A limit on one model's share runs out without stopping the account: it counts only when there is no other.
        var whole = windows.Where(w => !w.Scoped).ToList();
        var first = (whole.Count > 0 ? whole : windows).Select(w => w.Limit).OrderBy(l => l.LeftPct).ThenBy(l => l.RefillsAt ?? long.MaxValue).First();

        long? from = null, until = null;
        if (away is null && first.LeftPct > 0 && Get(a, "use", JsonValueKind.Object) is { } use && Get(use, "emptyAt", JsonValueKind.Object) is { } empty
            && Time(empty, "from") is { } f && (first.RefillsAt is not { } refill || f < refill))
            (from, until) = (f, Time(empty, "to"));
        return new(id, tool, name, away is null ? AccountOutlookStates.Ok : AccountOutlookStates.Old, asOf, first.LeftPct, first.RefillsAt,
            from, until, [.. windows.Select(w => w.Limit)]);
    }

    /// <summary>
    /// <paramref name="now"/> with what <paramref name="before"/> knew where it says nothing: an account without figures keeps
    /// the last ones, and one that is not listed any more stays, unless the same name of the same provider came back under
    /// another id (an id made from a sign-in changes with it).
    /// </summary>
    internal static IReadOnlyList<Account> Keep(IReadOnlyList<Account> before, IReadOnlyList<Account> now)
    {
        var had = before.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var kept = now.Select(a => a.State == AccountOutlookStates.Unknown && had.TryGetValue(a.Id, out var last) && last.LeftPct is not null
            ? AsOld(last) with { Name = a.Name } : a).ToList();
        kept.AddRange(before.Where(b => now.All(a => a.Id != b.Id && (a.Provider != b.Provider || a.Name != b.Name))).Select(AsOld));
        return kept.Count > MaxAccounts ? kept[..MaxAccounts] : kept;
    }

    /// <summary>The account as last known: how long it would have lasted is not said of old figures.</summary>
    internal static Account AsOld(Account a) => a.State == AccountOutlookStates.Ok
        ? a with { State = AccountOutlookStates.Old, EmptyFrom = null, EmptyUntil = null } : a;

    private static JsonElement? Get(JsonElement e, string name, JsonValueKind kind) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == kind ? v : null;

    private static string? Text(JsonElement e, string name) =>
        Get(e, name, JsonValueKind.String)?.GetString() is { } s ? s.Length > MaxTextChars ? s[..MaxTextChars] : s : null;

    private static double? Number(JsonElement e, string name) =>
        Get(e, name, JsonValueKind.Number) is { } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static long? Time(JsonElement e, string name) => Number(e, name) is { } ms and > 0 and < 1e14 ? (long)ms : null;
}
