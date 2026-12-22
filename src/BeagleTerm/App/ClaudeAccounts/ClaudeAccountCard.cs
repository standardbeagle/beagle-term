using System.Text.Json.Serialization;
using BeagleTerm.Capabilities;

namespace BeagleTerm.App.ClaudeAccounts;

/// <summary>What the user set for one account.</summary>
/// <param name="Threshold">Percent used at which the switch is offered.</param>
/// <param name="Early">An earlier percent to offer it at as well, or null.</param>
internal sealed record ClaudeAccountSetting(
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("browser")] string? Browser = null,
    [property: JsonPropertyName("profile")] string? Profile = null,
    [property: JsonPropertyName("threshold")] int Threshold = ClaudeAccountCard.DefaultThreshold,
    [property: JsonPropertyName("early")] int? Early = null)
{
    [JsonIgnore] public bool HasProfile => Browser is not null && Profile is not null;
}

/// <summary>A connected host's folders, as its daemon said.</summary>
internal sealed record ClaudeHostState(string Key, string Label, IReadOnlyList<ClaudeAccountFolder> Folders);

internal static class ClaudeSwitchStatus
{
    /// <summary>
    /// Not asked for; its login is starting; its link is there and an earlier page is open; the page is ready but was not put in
    /// front of someone at work; its page is open.
    /// </summary>
    public const string Offered = "offered", Starting = "starting", Next = "next", Ready = "ready", Waiting = "waiting";
    // The rest are ClaudeLoginOutcomes: verified, wrong-account, abandoned, timed-out, failed.
}

/// <summary>
/// One folder on one host the card can switch. <paramref name="Replaces"/> is the account it is signed in to now: a folder
/// holds one sign-in. <paramref name="Required"/>: Claude is running on it, so it stops when the account does.
/// </summary>
internal sealed record ClaudeSwitchTarget(
    [property: JsonPropertyName("hostKey")] string HostKey,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("dir")] string Dir,
    [property: JsonPropertyName("folder")] string Folder,
    [property: JsonPropertyName("replaces")] string Replaces,
    [property: JsonPropertyName("sessions")] int Sessions,
    [property: JsonPropertyName("required")] bool Required,
    [property: JsonPropertyName("stopped")] IReadOnlyList<ClaudeAccountSession> Stopped,
    [property: JsonPropertyName("newSessionsReady")] bool NewSessionsReady,
    [property: JsonPropertyName("status")] string Status = ClaudeSwitchStatus.Offered,
    [property: JsonPropertyName("detail")] string? Detail = null)
{
    [JsonIgnore] public (string, string) Key => (HostKey, Dir);
}

internal sealed record ClaudeNext(
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("usedPct")] double? UsedPct,
    [property: JsonPropertyName("roomPct")] double? RoomPct,
    [property: JsonPropertyName("resetsAt")] long? ResetsAt,
    [property: JsonPropertyName("suggested")] bool Suggested);

/// <summary>The card: which account is running out, which is next and why, and what switches.</summary>
/// <param name="Level"><c>out</c>: used up. <c>low</c>: at its threshold. <c>early</c>: at the earlier one.</param>
internal sealed record ClaudeAccountCard(
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("usedPct")] double UsedPct,
    [property: JsonPropertyName("window")] string? Window,
    [property: JsonPropertyName("resetsAt")] long? ResetsAt,
    [property: JsonPropertyName("next")] ClaudeNext? Next,
    [property: JsonPropertyName("targets")] IReadOnlyList<ClaudeSwitchTarget> Targets)
{
    internal const int DefaultThreshold = 99;

    /// <summary>What a dismissal is remembered by: the same shortage. A higher level, or the next period, asks again.</summary>
    [JsonIgnore] public string DismissKey => $"{Email}|{Level}|{ResetsAt}";

    /// <summary>The fullest limit of an account: any one of them stops it.</summary>
    internal static (double Used, ClaudeUsageWindow? Window) Fullest(ClaudeAccountUse a)
    {
        var w = a.Windows.MaxBy(w => w.UsedPct);
        return (a.Blocked ? 100 : w?.UsedPct ?? 0, w);
    }

    internal static ClaudeAccountSetting SettingOf(IReadOnlyList<ClaudeAccountSetting> settings, string email) =>
        settings.FirstOrDefault(s => Same(s.Email, email)) ?? new ClaudeAccountSetting(email);

    internal static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The card to show, or null: the fullest account at a percent of its own, or at the one the page opens by itself at, that a Claude session is running on now. One with no
    /// session has nothing to stop, and starting one there asks again.
    /// </summary>
    internal static ClaudeAccountCard? Decide(ClaudeUsageResponse usage, IReadOnlyList<ClaudeHostState> hosts,
        IReadOnlyList<ClaudeAccountSetting> settings, int? openAt = null)
    {
        ClaudeAccountCard? card = null;
        foreach (var a in usage.Accounts)
        {
            var (used, window) = Fullest(a);
            var set = SettingOf(settings, a.Email);
            var level = used >= 100 ? "out" : used >= set.Threshold ? "low" : used >= set.Early || used >= openAt ? "early" : null;
            if (level is null || (card is not null && card.UsedPct >= used)) continue;
            var next = NextAfter(usage, a.Email, settings);
            var targets = TargetsOn(hosts, a.Email, next?.Email);
            if (targets.Any(t => t.Required)) card = new(a.Email, level, used, window?.Name, window?.ResetsAt, next, targets);
        }
        return card;
    }

    /// <summary>ai-usage's pick when it can be used, else its fallback, else the emptiest account below its own threshold; null when none is.</summary>
    internal static ClaudeNext? NextAfter(ClaudeUsageResponse usage, string from, IReadOnlyList<ClaudeAccountSetting> settings)
    {
        var free = usage.Accounts.Where(a => !Same(a.Email, from) && !a.Blocked && a.Windows.Count > 0
            && Fullest(a).Used < SettingOf(settings, a.Email).Threshold).ToList();
        var suggested = free.FirstOrDefault(a => a.Id == usage.Pick) ?? free.FirstOrDefault(a => a.Id == usage.Fallback);
        return (suggested ?? free.MinBy(a => Fullest(a).Used)) is { } a ? NextOf(a, suggested is not null) : null;
    }

    internal static ClaudeNext NextOf(ClaudeAccountUse a, bool suggested) =>
        new(a.Email, Fullest(a).Used, a.RoomPct, Fullest(a).Window?.ResetsAt, suggested);

    /// <summary>Every folder signed in to <paramref name="from"/>, those with Claude running first.</summary>
    internal static IReadOnlyList<ClaudeSwitchTarget> TargetsOn(IReadOnlyList<ClaudeHostState> hosts, string from, string? to) =>
        [.. hosts.SelectMany(h => h.Folders.Where(f => Same(f.Email, from)).Select(f => new ClaudeSwitchTarget(h.Key, h.Label, f.Dir, f.Name,
                f.Email!, f.Sessions.Count, f.Sessions.Count > 0, [.. f.Sessions.Where(s => s.StoppedOnLimit && s.ProcessId is not null)],
                to is not null && h.Folders.Any(o => Same(o.Email, to)))))
            .OrderByDescending(t => t.Required)];
}
