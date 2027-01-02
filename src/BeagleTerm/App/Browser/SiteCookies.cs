using System.Globalization;
using System.Net;
using System.Text;

namespace BeagleTerm.App.Browser;

/// <summary>Where a request to a site comes from, as far as its cookies' SameSite asks.</summary>
internal enum RequestFrom
{
    /// <summary>The site's own page, or the user, who opened the address.</summary>
    Site,
    /// <summary>Another site's page led the panel there.</summary>
    AnotherSitesLink,
    /// <summary>Another site's page asked for it in any other way.</summary>
    AnotherSite,
}

/// <summary>
/// The cookies of the sites shown in browser panels, kept here because every panel's page has the web view's one host,
/// 127.0.0.1. Each site gets its own by its real address, by the rules of RFC 6265bis: domain, path, Secure, HttpOnly,
/// SameSite, the name prefixes and expiry. Panels on one site share them, and as in any browser so do the ports of one host.
///
/// Not .NET's CookieContainer: it has no SameSite, no public suffixes and no name prefixes, and lets a script replace an
/// HttpOnly cookie.
/// </summary>
internal sealed class SiteCookies(TimeProvider? time = null)
{
    /// <summary>One cookie. <see cref="Expires"/> is null for one that ends with BeagleTerm.</summary>
    internal sealed record Cookie(string Name, string Value, string Domain, bool HostOnly, string Path, bool Secure, bool HttpOnly,
        SameSite SameSite, DateTimeOffset? Expires, DateTimeOffset Created)
    {
        /// <summary>When it was last sent or read, on the store's own counter.</summary>
        public long LastUsed { get; set; }

        public override string ToString() => Domain; // never the value in a log
    }

    internal enum SameSite { Lax, Strict, None }

    private const int MaxNameAndValue = 4096;
    private const int MaxAttribute = 1024;
    internal const int MaxPerSite = 180;
    internal const int MaxInAll = 3000;
    private static readonly TimeSpan LongestLife = TimeSpan.FromDays(400);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly List<Cookie> _cookies = [];
    private long _useClock;

    /// <summary>The Cookie header of a request for <paramref name="url"/>, or null when the site has none for it.</summary>
    public string? HeaderFor(Uri url, RequestFrom from) => Text(url, from, forScript: false) is { Length: > 0 } header ? header : null;

    /// <summary>What a page at <paramref name="url"/> reads from document.cookie.</summary>
    public string ForScript(Uri url) => Text(url, RequestFrom.Site, forScript: true);

    private string Text(Uri url, RequestFrom from, bool forScript)
    {
        var host = HostOf(url);
        var secure = IsSecure(url);
        lock (_gate)
        {
            DropExpired();
            var sent = _cookies.Where(c => (c.HostOnly ? c.Domain == host : IsUnder(host, c.Domain))
                    && PathMatches(url.AbsolutePath, c.Path)
                    && (secure || !c.Secure)
                    && !(forScript && c.HttpOnly)
                    && (from == RequestFrom.Site || c.SameSite == SameSite.None
                        || (from == RequestFrom.AnotherSitesLink && c.SameSite == SameSite.Lax)))
                .OrderByDescending(c => c.Path.Length).ThenBy(c => c.Created).ToList();
            foreach (var c in sent) c.LastUsed = ++_useClock;
            return string.Join("; ", sent.Select(c => c.Name.Length == 0 ? c.Value : $"{c.Name}={c.Value}"));
        }
    }

    /// <summary>Takes a Set-Cookie header of an answer from <paramref name="url"/>. One that breaks the rules is ignored, as browsers do.</summary>
    public void Take(Uri url, string setCookie, RequestFrom from) => Take(url, setCookie, from, byScript: false);

    /// <summary>Takes what a page at <paramref name="url"/> wrote to document.cookie.</summary>
    public void TakeFromScript(Uri url, string cookie) => Take(url, cookie, RequestFrom.Site, byScript: true);

    private void Take(Uri url, string text, RequestFrom from, bool byScript)
    {
        var now = _time.GetUtcNow();
        if (Parse(url, text, now) is not { } cookie) return;
        if (byScript && cookie.HttpOnly) return;
        if (from == RequestFrom.AnotherSite && cookie.SameSite != SameSite.None) return;
        var host = HostOf(url);

        lock (_gate)
        {
            DropExpired();
            // A page without encryption does not replace a Secure cookie, nor hide it behind one of the same name.
            if (!cookie.Secure && !IsSecure(url) && _cookies.Any(c => c.Secure && c.Name == cookie.Name
                    && (IsUnder(c.Domain, cookie.Domain) || IsUnder(cookie.Domain, c.Domain)) && PathMatches(cookie.Path, c.Path)))
                return;

            var at = _cookies.FindIndex(c => c.Name == cookie.Name && c.Domain == cookie.Domain && c.HostOnly == cookie.HostOnly && c.Path == cookie.Path);
            if (at >= 0)
            {
                if (byScript && _cookies[at].HttpOnly) return;
                cookie = cookie with { Created = _cookies[at].Created };
                _cookies.RemoveAt(at);
            }
            if (cookie.Expires <= now) return;
            cookie.LastUsed = ++_useClock;
            _cookies.Add(cookie);

            var site = PublicSuffixes.SiteOf(host);
            MakeRoom(c => PublicSuffixes.SiteOf(c.Domain) == site, MaxPerSite);
            MakeRoom(_ => true, MaxInAll);
        }
    }

    /// <summary>Drops every cookie of the site of <paramref name="url"/>, as its Clear-Site-Data asks.</summary>
    public void Clear(Uri url)
    {
        if (!IsSecure(url)) return;
        var site = PublicSuffixes.SiteOf(HostOf(url));
        lock (_gate) _cookies.RemoveAll(c => PublicSuffixes.SiteOf(c.Domain) == site);
    }

    /// <summary>Drops the longest unused of those <paramref name="counted"/> while there are more than <paramref name="most"/>.</summary>
    private void MakeRoom(Func<Cookie, bool> counted, int most)
    {
        if (_cookies.Count <= most) return;
        foreach (var c in _cookies.Where(counted).OrderByDescending(c => c.LastUsed).Skip(most).ToList()) _cookies.Remove(c);
    }

    private void DropExpired()
    {
        var now = _time.GetUtcNow();
        _cookies.RemoveAll(c => c.Expires <= now);
    }

    private static Cookie? Parse(Uri url, string text, DateTimeOffset now)
    {
        if (text.Any(c => char.IsControl(c) && c != '\t')) return null;
        var parts = text.Split(';');
        var pair = parts[0].Split('=', 2);
        var (name, value) = pair.Length == 2 ? (pair[0].Trim(), pair[1].Trim()) : ("", pair[0].Trim());
        if (name.Length + value.Length == 0 || Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value) > MaxNameAndValue) return null;

        string? domain = null, path = null;
        bool secure = false, httpOnly = false, hasMaxAge = false;
        var sameSite = SameSite.Lax;
        DateTimeOffset? expires = null;
        foreach (var part in parts.Skip(1))
        {
            var attribute = part.Split('=', 2);
            var said = attribute.Length == 2 ? attribute[1].Trim() : "";
            if (said.Length > MaxAttribute) continue;
            switch (attribute[0].Trim().ToLowerInvariant())
            {
                case "domain": domain = said.TrimStart('.').ToLowerInvariant(); break;
                case "path": path = said.StartsWith('/') ? said : null; break;
                case "secure": secure = true; break;
                case "httponly": httpOnly = true; break;
                case "samesite":
                    sameSite = said.ToLowerInvariant() switch { "strict" => SameSite.Strict, "none" => SameSite.None, _ => SameSite.Lax };
                    break;
                case "max-age" when said.Length > 0 && (char.IsAsciiDigit(said[0]) || said[0] == '-') && said.Skip(1).All(char.IsAsciiDigit):
                    hasMaxAge = true;
                    expires = said[0] == '-' ? DateTimeOffset.MinValue
                        : now + (double.Parse(said, CultureInfo.InvariantCulture) is var s && s < LongestLife.TotalSeconds ? TimeSpan.FromSeconds(s) : LongestLife);
                    break;
                case "expires" when !hasMaxAge:
                    if (ParseDate(said) is { } date) expires = date > now + LongestLife ? now + LongestLife : date;
                    break;
            }
        }

        var host = HostOf(url);
        var hostOnly = true;
        if (!string.IsNullOrEmpty(domain))
        {
            if (!domain.All(char.IsAscii))
            {
                try { domain = new IdnMapping().GetAscii(domain); }
                catch (ArgumentException) { return null; }
            }
            if (!IsUnder(host, domain)) return null;
            if (!IPAddress.TryParse(host, out _))
            {
                if (!PublicSuffixes.IsPublicSuffix(domain)) hostOnly = false;
                else if (domain != host) return null;
            }
        }

        if (secure && !IsSecure(url)) return null;
        if (sameSite == SameSite.None && !secure) return null;
        // A nameless cookie is sent as its value alone, so its value must not pass for a prefixed name either.
        var shown = name.Length == 0 ? value : name;
        if (shown.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase) && (!secure || name.Length == 0)) return null;
        if (shown.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase) && (!secure || name.Length == 0 || !string.IsNullOrEmpty(domain) || path != "/")) return null;

        return new Cookie(name, value, hostOnly ? host : domain!, hostOnly, path ?? DefaultPath(url.AbsolutePath), secure, httpOnly, sameSite, expires, now);
    }

    /// <summary>Whether two addresses belong to one site: one scheme and one registered name.</summary>
    public static bool SameSiteAs(Uri one, Uri other) =>
        one.Scheme == other.Scheme && PublicSuffixes.SiteOf(HostOf(one)) == PublicSuffixes.SiteOf(HostOf(other));

    private static string HostOf(Uri url) => url.IdnHost.ToLowerInvariant().TrimEnd('.');

    /// <summary>Encrypted, or this computer, which browsers take for as good.</summary>
    private static bool IsSecure(Uri url) => url.Scheme == "https" || url.IsLoopback || HostOf(url).EndsWith(".localhost", StringComparison.Ordinal);

    private static bool IsUnder(string host, string domain) =>
        host == domain || (host.EndsWith("." + domain, StringComparison.Ordinal) && !IPAddress.TryParse(host, out _));

    private static bool PathMatches(string path, string cookiePath) =>
        path.StartsWith(cookiePath, StringComparison.Ordinal)
        && (path.Length == cookiePath.Length || cookiePath.EndsWith('/') || path[cookiePath.Length] == '/');

    private static string DefaultPath(string path) => path.LastIndexOf('/') is > 0 and var slash ? path[..slash] : "/";

    /// <summary>A cookie's date as browsers read it (RFC 6265, 5.1.1): its parts in any order, between any separators.</summary>
    internal static DateTimeOffset? ParseDate(string text)
    {
        int? hour = null, minute = null, second = null, day = null, month = null, year = null;
        const string months = "janfebmaraprmayjunjulaugsepoctnovdec";
        foreach (var token in text.Split(text.Where(c => !char.IsAsciiLetterOrDigit(c) && c != ':').Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries))
        {
            var digits = token.TakeWhile(char.IsAsciiDigit).Count();
            if (hour is null && token.Split(':') is { Length: 3 } clock && clock[0].Length is 1 or 2 && clock[1].Length is 1 or 2
                && int.TryParse(clock[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                && int.TryParse(clock[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m)
                && int.TryParse(string.Concat(clock[2].TakeWhile(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out var s))
                (hour, minute, second) = (h, m, s);
            else if (day is null && digits is 1 or 2) day = int.Parse(token[..digits], CultureInfo.InvariantCulture);
            else if (month is null && token.Length >= 3 && months.IndexOf(token[..3].ToLowerInvariant(), StringComparison.Ordinal) is >= 0 and var at && at % 3 == 0) month = at / 3 + 1;
            else if (year is null && digits is >= 2 and <= 4) year = int.Parse(token[..digits], CultureInfo.InvariantCulture);
        }
        if (year is >= 70 and <= 99) year += 1900;
        else if (year is >= 0 and <= 69) year += 2000;
        if (hour is not <= 23 || minute is not <= 59 || second is not <= 59 || month is null || year is not >= 1601) return null;
        if (day is not >= 1 || day > DateTime.DaysInMonth(year.Value, month.Value)) return null;
        return new DateTimeOffset(year.Value, month.Value, day.Value, hour.Value, minute.Value, second.Value, TimeSpan.Zero);
    }
}
