using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

/// <summary>The capability's decisions, as pure functions.</summary>
internal static partial class ClaudeAccountRules
{
    internal const int MaxEmailChars = 254;

    /// <summary>An address safe to hand to a command as one argument: it can never read as an option.</summary>
    internal static bool IsEmail(string? s) => s is { Length: > 2 and <= MaxEmailChars } && EmailShape().IsMatch(s);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._%+'-]*@[A-Za-z0-9][A-Za-z0-9.-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex EmailShape();

    internal static bool SameAccount(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How a sign-in ended. The folder's own sign-in decides, read back after the login process is gone; the exit code and a
    /// cancel only explain a folder that did not become the account asked for. So an Authorize that lands in the same moment
    /// as a cancel is reported as what it did, never as "given up".
    /// </summary>
    /// <param name="asked">Null: whoever the user signs in as. The folder may have named an account before, whose sign-in had expired.</param>
    internal static ClaudeLoginResult Decide(string? asked, ClaudeWho before, ClaudeWho after, bool finished, bool cancelled, bool timedOut)
    {
        var changed = before.Read && after.Email is not null && !SameAccount(after.Email, before.Email);
        // Named by the folder all along, it proves nothing by itself: its sign-in may have expired.
        if (SameAccount(after.Email, asked) && (finished || changed || !before.Read)) return new(ClaudeLoginOutcomes.Verified, after.Email);
        if (after.Email is not null && (finished || changed)) return new(asked is null ? ClaudeLoginOutcomes.Verified : ClaudeLoginOutcomes.WrongAccount, after.Email);
        return new(cancelled ? ClaudeLoginOutcomes.Abandoned : timedOut ? ClaudeLoginOutcomes.TimedOut : ClaudeLoginOutcomes.Failed, after.Email);
    }

    /// <summary>Whether the end of a Claude session's screen says it stopped on a usage limit.</summary>
    internal static bool SaysLimit(string? screenTail) => screenTail is not null && LimitWords().IsMatch(screenTail);

    [GeneratedRegex(@"hit your (?:[\w-]+ ){0,3}limit|usage limit reached", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LimitWords();

    private static readonly ClaudeUsageResponse NoUsage = new(false, 0, [], null, null);

    /// <summary>The Claude accounts of <c>ai-usage pace --json</c>. An older ai-usage gives only the weekly window.</summary>
    internal static ClaudeUsageResponse ParseUsage(string? json)
    {
        if (json is null) return NoUsage;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("accounts", out var list) || list.ValueKind != JsonValueKind.Array) return NoUsage;
            var accounts = new List<ClaudeAccountUse>();
            foreach (var a in list.EnumerateArray())
            {
                if (Text(a, "tool") != "claude" || Text(a, "id") is not { } id || Text(a, "label") is not { } email || !IsEmail(email)) continue;
                var windows = new List<ClaudeUsageWindow>();
                if (a.TryGetProperty("windows", out var ws) && ws.ValueKind == JsonValueKind.Array)
                    foreach (var w in ws.EnumerateArray()) Add(windows, w, "name");
                else if (a.TryGetProperty("pace", out var p)) Add(windows, p, "window");
                accounts.Add(new(id, email, Text(a, "state") ?? "unknown", Number(a, "roomPct") ?? 0,
                    a.TryGetProperty("blocked", out var b) && b.ValueKind == JsonValueKind.True, windows));
            }
            return new(true, (long)(Number(root, "at") ?? 0), accounts, Text(root, "pick"), Text(root, "fallback"));
        }
        catch (JsonException) { return NoUsage; }

        static void Add(List<ClaudeUsageWindow> to, JsonElement w, string name)
        {
            if (Text(w, name) is { } n && Number(w, "usedPct") is { } used) to.Add(new(n, Math.Clamp(used, 0, 100), (long?)Number(w, "resetsAt")));
        }
        static string? Text(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static double? Number(JsonElement e, string n) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }
}
