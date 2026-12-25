using System.Globalization;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.Formatting;

/// <summary>
/// How one person reads dates, times and numbers: what their window reported, or this computer's own. Everything
/// stored, logged or sent stays UTC ISO 8601 and invariant; this is only for text made here for a person, and it is
/// the one place in .NET that makes it (<c>FormatOwnerInvariantTests</c>). The window's twin is
/// <c>lib/utils/formats.svelte.ts</c>, bctl's <c>formats.go</c>; <c>tests/fixtures/formats-vectors.json</c> holds the three together.
/// </summary>
/// <param name="Locale">BCP 47, "de-DE".</param>
/// <param name="TimeZone">IANA, "Asia/Kolkata".</param>
/// <param name="HourCycle">"h12" or "h23".</param>
/// <param name="FirstDay">First day of the week, ISO: 1 Monday … 7 Sunday.</param>
public sealed partial record ViewerFormats(string Locale, string TimeZone, string HourCycle, int FirstDay)
{
    public const string H12 = "h12";
    public const string H23 = "h23";
    private const int MaxLocaleChars = 64;
    private const int MaxZoneChars = 64;

    /// <summary>The formats these values name, or null and the field that is wrong. Values come from a client.</summary>
    public static (ViewerFormats? Formats, string? Wrong) From(string? locale, string? timeZone, string? hourCycle, int? firstDay)
    {
        // A tag this host has no data for (no ICU, a rare language) is kept: the terminals and other programs may know it.
        if (locale is null || locale.Length > MaxLocaleChars || !LocaleTag().IsMatch(locale)) return (null, "locale");
        if (timeZone is null || timeZone.Length > MaxZoneChars || CurrentName(timeZone) is not { } zone) return (null, "timeZone");
        if (hourCycle is not (H12 or H23)) return (null, "hourCycle");
        if (firstDay is not (>= 1 and <= 7)) return (null, "firstDay");
        return (new ViewerFormats(locale, zone, hourCycle, firstDay.Value), null);
    }

    /// <summary>This computer's own: what is used until a window has reported.</summary>
    public static ViewerFormats Host()
    {
        var culture = CultureInfo.CurrentCulture;
        var zone = TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
            : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "UTC";
        // LANG=C, or a user who switched ICU off for .NET: a named culture may not exist here, so none is asked for.
        if (culture.Name.Length == 0) return new ViewerFormats("en-GB", zone, H23, 1);
        var first = culture.DateTimeFormat.FirstDayOfWeek;
        return new ViewerFormats(culture.Name, zone, Is12Hour(culture.DateTimeFormat.ShortTimePattern) ? H12 : H23,
            first == DayOfWeek.Sunday ? 7 : (int)first);
    }

    /// <summary>"Mon 1:55 PM"; with its date once it is six days away or more, where a weekday alone names the wrong week.</summary>
    public string DayClock(DateTimeOffset at, DateTimeOffset now)
    {
        var far = (at - now).Duration() >= TimeSpan.FromDays(6);
        return Say(at, (far ? "ddd d MMM " : "ddd ") + TimePattern);
    }

    /// <summary>The time alone while it is today for the viewer, else <see cref="DayClock"/>.</summary>
    public string Clock(DateTimeOffset at, DateTimeOffset now) =>
        In(at).Date == In(now).Date ? Say(at, TimePattern) : DayClock(at, now);

    /// <summary>The time to the second with its zone, "1:55:30 PM UTC-6": for a deadline, which someone in another zone may read too.</summary>
    public string ExactClock(DateTimeOffset at) =>
        Say(at, WithSeconds(TimePattern)) + (Zone is null ? "" : " " + ZoneLabel(at));

    /// <summary>A pattern whose separator is a word ("HH 'h' mm" in fr-CA) has no place for seconds; digits and colons are read everywhere.</summary>
    private static string WithSeconds(string pattern)
    {
        var exact = Minutes().Replace(pattern, "$1mm$1ss");
        return exact != pattern ? exact : Is12Hour(pattern) ? "h:mm:ss tt" : "HH:mm:ss";
    }

    /// <summary>The viewer's calendar day, in their short date form.</summary>
    public string Day(DateTimeOffset at) =>
        // A host without ICU has only the invariant culture, whose month-first date would mislead most of its readers.
        Say(at, GlobalizationFallback.IsActive || Culture.Name.Length == 0 ? "yyyy-MM-dd" : Culture.DateTimeFormat.ShortDatePattern);

    /// <summary>A number the way the viewer writes it, "1,048,576" or "3,1", with at most <paramref name="decimals"/> decimals.</summary>
    public string Number(double value, int decimals = 0) =>
        value.ToString(decimals > 0 ? "#,0." + new string('#', decimals) : "#,0", Culture).Replace('\u202f', '\u00a0');

    /// <summary>The zone's offset at that instant, "UTC-6", "UTC+5:30": .NET has no short zone names on every system.</summary>
    public string ZoneLabel(DateTimeOffset at)
    {
        var o = In(at).Offset;
        if (o == TimeSpan.Zero) return "UTC";
        var abs = o.Duration();
        return $"UTC{(o < TimeSpan.Zero ? '-' : '+')}{abs.Hours}{(abs.Minutes == 0 ? "" : ":" + abs.Minutes.ToString("00", CultureInfo.InvariantCulture))}";
    }

    /// <summary>The viewer's zone; null when this host has no data for it (no tzdata, a zone newer than its copy).</summary>
    private TimeZoneInfo? Zone => TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var z) ? z : null;

    /// <summary>The viewer's zone, or UTC on a host without data for it.</summary>
    public TimeZoneInfo ZoneOrUtc() => Zone ?? TimeZoneInfo.Utc;

    private DateTimeOffset In(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, ZoneOrUtc());

    /// <summary>
    /// The name this host knows the zone by, or null for what is no zone. Browsers still report some zones by the name
    /// they had ("Asia/Calcutta"), which many Linux hosts no longer ship. A zone in a real area that this host has no data
    /// for is kept as it is: refusing it would lose the user's language and clock as well.
    /// </summary>
    private static string? CurrentName(string zone)
    {
        if (!ZoneName().IsMatch(zone)) return null;
        var name = Renamed.GetValueOrDefault(zone, zone);
        if (TimeZoneInfo.TryFindSystemTimeZoneById(name, out _)) return name;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _)) return zone;
        return name is "UTC" or "GMT" || Areas.Contains(name.Split('/')[0]) && name.Contains('/') ? name : null;
    }

    private static readonly HashSet<string> Areas = new(StringComparer.Ordinal)
    {
        "Africa", "America", "Antarctica", "Arctic", "Asia", "Atlantic", "Australia", "Etc", "Europe", "Indian", "Pacific",
    };

    /// <summary>The zones ICU, and so every browser, names by their former IANA name.</summary>
    private static readonly Dictionary<string, string> Renamed = new(StringComparer.Ordinal)
    {
        ["Africa/Asmera"] = "Africa/Asmara",
        ["America/Buenos_Aires"] = "America/Argentina/Buenos_Aires",
        ["America/Catamarca"] = "America/Argentina/Catamarca",
        ["America/Coral_Harbour"] = "America/Atikokan",
        ["America/Cordoba"] = "America/Argentina/Cordoba",
        ["America/Godthab"] = "America/Nuuk",
        ["America/Indianapolis"] = "America/Indiana/Indianapolis",
        ["America/Jujuy"] = "America/Argentina/Jujuy",
        ["America/Louisville"] = "America/Kentucky/Louisville",
        ["America/Mendoza"] = "America/Argentina/Mendoza",
        ["Asia/Calcutta"] = "Asia/Kolkata",
        ["Asia/Katmandu"] = "Asia/Kathmandu",
        ["Asia/Rangoon"] = "Asia/Yangon",
        ["Asia/Saigon"] = "Asia/Ho_Chi_Minh",
        ["Atlantic/Faeroe"] = "Atlantic/Faroe",
        ["Europe/Kiev"] = "Europe/Kyiv",
        ["Pacific/Enderbury"] = "Pacific/Kanton",
        ["Pacific/Ponape"] = "Pacific/Pohnpei",
        ["Pacific/Truk"] = "Pacific/Chuuk",
    };

    /// <summary>Whether a pattern's clock is 12-hour. Quoted text is no field: fr-CA writes "HH 'h' mm".</summary>
    private static bool Is12Hour(string pattern) => QuotedText().Replace(pattern, "").Contains('h');

    private CultureInfo Culture => CultureOf(Locale) ?? CultureInfo.InvariantCulture;

    private string TimePattern
    {
        get
        {
            var own = Culture.DateTimeFormat.ShortTimePattern;
            if (HourCycle == H12) return Is12Hour(own) ? own : "h:mm tt";
            return Is12Hour(own) ? "HH:mm" : own.Contains("HH", StringComparison.Ordinal) ? own : own.Replace("H", "HH", StringComparison.Ordinal);
        }
    }

    // ICU puts a narrow no-break space before AM/PM, which many terminal fonts lack.
    // A time that could not be put in the viewer's zone says that it is UTC.
    private string Say(DateTimeOffset at, string pattern) =>
        In(at).ToString(pattern, Culture).Replace('\u202f', ' ') + (Zone is null ? " UTC" : "");

    /// <summary>The culture without the tag's -u- extension (its clock is <see cref="HourCycle"/>); null when there is none.</summary>
    private static CultureInfo? CultureOf(string locale)
    {
        var ext = locale.IndexOf("-u-", StringComparison.OrdinalIgnoreCase);
        try { return CultureInfo.GetCultureInfo(ext < 0 ? locale : locale[..ext]); }
        catch (CultureNotFoundException) { return null; }
    }

    [GeneratedRegex(@"([:.])mm", RegexOptions.CultureInvariant)]
    private static partial Regex Minutes();

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8}){0,8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocaleTag();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_+-]*(/[A-Za-z0-9_+-]+){0,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ZoneName();

    [GeneratedRegex("'[^']*'", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedText();
}
