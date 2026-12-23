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
        if (timeZone is null || timeZone.Length > MaxZoneChars || !ZoneName().IsMatch(timeZone) || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
            return (null, "timeZone");
        if (hourCycle is not (H12 or H23)) return (null, "hourCycle");
        if (firstDay is not (>= 1 and <= 7)) return (null, "firstDay");
        return (new ViewerFormats(locale, timeZone, hourCycle, firstDay.Value), null);
    }

    /// <summary>This computer's own: what is used until a window has reported.</summary>
    public static ViewerFormats Host()
    {
        var culture = CultureInfo.CurrentCulture.Name.Length > 0 ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo("en-GB");
        var zone = TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
            : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "UTC";
        var first = culture.DateTimeFormat.FirstDayOfWeek;
        return new ViewerFormats(culture.Name, zone, culture.DateTimeFormat.ShortTimePattern.Contains('h') ? H12 : H23,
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
    public string ExactClock(DateTimeOffset at) => Say(at, Minutes().Replace(TimePattern, "$1mm$1ss")) + " " + ZoneLabel(at);

    /// <summary>The viewer's calendar day, in their short date form.</summary>
    public string Day(DateTimeOffset at) =>
        // A host without ICU has only the invariant culture, whose month-first date would mislead most of its readers.
        Say(at, GlobalizationFallback.IsActive || Culture.Name.Length == 0 ? "yyyy-MM-dd" : Culture.DateTimeFormat.ShortDatePattern);

    /// <summary>The zone's offset at that instant, "UTC-6", "UTC+5:30": .NET has no short zone names on every system.</summary>
    public string ZoneLabel(DateTimeOffset at)
    {
        var o = In(at).Offset;
        if (o == TimeSpan.Zero) return "UTC";
        var abs = o.Duration();
        return $"UTC{(o < TimeSpan.Zero ? '-' : '+')}{abs.Hours}{(abs.Minutes == 0 ? "" : ":" + abs.Minutes.ToString("00", CultureInfo.InvariantCulture))}";
    }

    private DateTimeOffset In(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, TimeZoneInfo.FindSystemTimeZoneById(TimeZone));

    private CultureInfo Culture => CultureOf(Locale) ?? CultureInfo.InvariantCulture;

    private string TimePattern
    {
        get
        {
            var own = Culture.DateTimeFormat.ShortTimePattern;
            if (HourCycle == H12) return own.Contains('h') ? own : "h:mm tt";
            return own.Contains('h') ? "HH:mm" : own.Contains("HH", StringComparison.Ordinal) ? own : own.Replace("H", "HH", StringComparison.Ordinal);
        }
    }

    // ICU puts a narrow no-break space before AM/PM, which many terminal fonts lack.
    private string Say(DateTimeOffset at, string pattern) => In(at).ToString(pattern, Culture).Replace('\u202f', ' ');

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
}
