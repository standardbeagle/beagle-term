using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// When a service that runs is stopped and started anew before it does harm (docs/features/services.md): too old, too large,
/// growing, standing still, or failing its health command. The declaration only carries these: tman does it (its feature
/// <c>recycle</c>), and nothing else here ever does. <see cref="Read"/> takes what tman takes and no more, because a value that
/// tman refuses is a service that cannot start.
/// </summary>
internal sealed record RecycleRules(string? After = null, string? Mem = null, string? Growth = null, string? Stall = null, string? Health = null,
    string? HealthEvery = null, int? HealthFails = null, string? Window = null, string? Wait = null)
{
    internal const int MaxHealthChars = 1024, MaxHealthFails = 100;

    /// <summary>Its word in services.kdl, in a request, and as tman's flag.</summary>
    private static readonly (string Kdl, string Wire, string Flag, Func<RecycleRules, string?> Of)[] Words =
    [
        ("after", "after", "--recycle-after", r => r.After),
        ("mem", "mem", "--recycle-mem", r => r.Mem),
        ("growth", "growth", "--recycle-growth", r => r.Growth),
        ("stall", "stall", "--recycle-stall", r => r.Stall),
        ("health", "health", "--health", r => r.Health),
        ("health-every", "healthEvery", "--health-every", r => r.HealthEvery),
        ("health-fails", "healthFails", "--health-fails", r => r.HealthFails?.ToString(CultureInfo.InvariantCulture)),
        ("window", "window", "--recycle-window", r => r.Window),
        ("wait", "wait", "--recycle-wait", r => r.Wait),
    ];

    private static readonly Regex DurationPattern = new(@"^([1-9][0-9]{0,3})([smhd])\z", RegexOptions.CultureInvariant);
    private static readonly Regex SizePattern = new(@"^[1-9][0-9]{0,5}[mg]\z", RegexOptions.CultureInvariant);
    private static readonly Regex HoursPattern = new(@"^([01][0-9]|2[0-3]):([0-5][0-9])-([01][0-9]|2[0-3]):([0-5][0-9])\z", RegexOptions.CultureInvariant);
    private static readonly Regex GrowthPattern = new(@"^[1-9][0-9]{0,3}%\z", RegexOptions.CultureInvariant);

    /// <summary>What was said of each, by its word in services.kdl or in a request. (null, null) when nothing was.</summary>
    internal static (RecycleRules? Rules, string? Problem) Read(IReadOnlyDictionary<string, string?> said, bool wire)
    {
        if (said.Count == 0) return (null, null);
        foreach (var key in said.Keys)
            if (!Words.Any(w => (wire ? w.Wire : w.Kdl) == key))
                return (null, "recycle takes " + string.Join(", ", Words.Select(w => wire ? w.Wire : w.Kdl)));
        string? Of(string kdl) => said.GetValueOrDefault(wire ? Words.First(w => w.Kdl == kdl).Wire : kdl);
        bool Has(string kdl) => said.ContainsKey(wire ? Words.First(w => w.Kdl == kdl).Wire : kdl);

        if (Has("after") && !(Duration(Of("after")) >= TimeSpan.FromMinutes(1))) return (null, "recycle after is a time of at least 1m, such as 24h");
        if (Has("mem") && !SizePattern.IsMatch(Of("mem") ?? "")) return (null, "recycle mem is a size such as 512m or 1g");
        if (Has("growth") && !GrowthPattern.IsMatch(Of("growth") ?? "")) return (null, "recycle growth is a percentage such as 50%");
        if (Has("stall") && Duration(Of("stall")) is null) return (null, "recycle stall is a time such as 10m");
        if (Has("health") && (Of("health") is not { Length: <= MaxHealthChars } h || string.IsNullOrWhiteSpace(h) || h.Any(char.IsControl)))
            return (null, $"recycle health is a command on one line, at most {MaxHealthChars} characters");
        if (Has("health-every") && Duration(Of("health-every")) is null) return (null, "recycle health-every is a time such as 30s");
        int? fails = null;
        if (Has("health-fails"))
        {
            if (!int.TryParse(Of("health-fails"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > MaxHealthFails)
                return (null, $"recycle health-fails is a whole number, 1 to {MaxHealthFails}");
            fails = n;
        }
        if (Has("window") && !AreHours(Of("window"))) return (null, "recycle window is two times of day at least 2 minutes apart, such as 02:00-05:00");
        if (Has("wait") && Of("wait") != "0" && Duration(Of("wait")) is null) return (null, "recycle wait is a time such as 1h, or 0");
        // One that could never act is refused, as tman does: whoever wrote it counts on it.
        if (!Has("health") && (Has("health-every") || Has("health-fails"))) return (null, "recycle health-every and health-fails go with health");
        if (!Has("after") && !Has("growth") && (Has("window") || Has("wait"))) return (null, "recycle window and wait go with after or growth");
        return (new RecycleRules(Of("after"), Of("mem"), Of("growth"), Of("stall"), Of("health"), Of("health-every"), fails, Of("window"), Of("wait")), null);
    }

    /// <summary>From a request's <c>recycle</c> object.</summary>
    internal static (RecycleRules? Rules, string? Problem) Read(JsonElement? value)
    {
        if (value is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v) return (null, null);
        if (v.ValueKind != JsonValueKind.Object) return (null, "recycle is an object");
        var said = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var p in v.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.Null) continue;
            if (said.Count >= Words.Length) return (null, "recycle says something twice, or too much");
            said[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Number => p.Value.GetRawText(),
                _ => null,
            };
        }
        return Read(said, wire: true);
    }

    private static TimeSpan? Duration(string? text)
    {
        if (DurationPattern.Match(text ?? "") is not { Success: true } m) return null;
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch { "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n), "h" => TimeSpan.FromHours(n), _ => TimeSpan.FromDays(n) };
    }

    /// <summary>Two times of day, the second at least 2 minutes after the first, over midnight too.</summary>
    private static bool AreHours(string? text)
    {
        if (HoursPattern.Match(text ?? "") is not { Success: true } m) return false;
        int Part(int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        const int day = 24 * 60;
        return (Part(3) * 60 + Part(4) - Part(1) * 60 - Part(2) + day) % day >= 2;
    }

    /// <summary>What <c>tman run --service</c> is given for them.</summary>
    internal IEnumerable<string> Flags() => Words.Where(w => w.Of(this) is not null).SelectMany(w => new[] { w.Flag, w.Of(this)! });

    /// <summary>The words of the <c>recycle</c> node, with their values.</summary>
    internal IEnumerable<(string Word, string Value)> Said() => Words.Where(w => w.Of(this) is not null).Select(w => (w.Kdl, w.Of(this)!));

    /// <summary>As a request carries them, for the spawn.</summary>
    internal Dictionary<string, string> Wire() => Words.Where(w => w.Of(this) is not null).ToDictionary(w => w.Wire, w => w.Of(this)!);

    /// <summary>As everybody may see them: a health command that seems to hold a credential is not shown.</summary>
    internal Dictionary<string, string> Shown() => (Health is null ? this : this with { Health = AddonRules.ShownLine(Health) }).Wire();

    /// <summary>Whether part of the health command is kept from whoever is shown it.</summary>
    internal bool Hides => Health is not null && AddonRules.ShownLine(Health) != Health;

    /// <summary>Which rules these are, without saying them.</summary>
    internal string Stamp => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', Flags()))))[..16].ToLowerInvariant();
}

/// <summary>How a service's recycling stands (<see cref="AddonView.Recycling"/>).</summary>
/// <param name="State"><see cref="On"/>, <see cref="NextStart"/> or <see cref="NeedsTman"/>; null: its entry asks for none.</param>
internal sealed record RecycleView(string? State, SupervisedRun? Run)
{
    /// <summary>tman was given these rules with the copy that runs, or will be with the next one while none does.</summary>
    internal const string On = "on";
    /// <summary>The copy that runs was started without them.</summary>
    internal const string NextStart = "next-start";
    /// <summary>No tman recycles it: this host has none that can, or the program does not run under it.</summary>
    internal const string NeedsTman = "needs-tman";
}

/// <param name="Reason">age, memory, growth, stall or health.</param>
/// <param name="MemAfterMb">What the next copy held after a minute; null until then.</param>
internal sealed record Recycled(DateTimeOffset At, string Reason, long? MemBeforeMb, long? MemAfterMb);

/// <summary>Recycled for its memory three times in a day.</summary>
internal sealed record ServiceLeak(DateTimeOffset At, string Reason, double? MbPerHour);
