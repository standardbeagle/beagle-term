using Microsoft.Extensions.Primitives;

namespace BeagleTerm.Web;

/// <summary>
/// Whose the cookies at the pages' address are. A cookie does not say which port set it, so every other program on this computer's name
/// has its cookies sent here too, and the page only gets its own (tests/Statewalk/models/checked/page-cookies.kdl).
/// <para><b>The page's own</b> are those its server set, and those whose name first came with one of its requests, which its scripts set.
/// They go to its server, and are expired when another dev server's page opens (<see cref="Expiries"/>).</para>
/// <para><b>Others'</b> are those whose name came along when the page was opened. They are neither passed on nor expired. When the page's
/// server sets one of that name, exactly the one it set is the page's.</para>
/// <para>Not known here: a cookie of another program that is for one path only, that is set while the page is open, or that
/// takes a name the page used before. It counts as the page's.</para>
/// </summary>
internal sealed class PageCookies
{
    /// <summary>Of each kind. A cookie past that could not be taken back, so it is neither set nor passed on.</summary>
    internal const int MaxCookies = 128;
    internal const int MaxNameChars = 256;
    /// <summary>Names of others. With more than that nobody knows any more whose a new name is, and none is passed on.</summary>
    internal const int MaxOthers = 512;
    /// <summary>Twice what a browser keeps.</summary>
    private const int MaxCookieChars = 8 * 1024;
    /// <summary>Of one cookie: answers and requests cross, so the browser may still send one of the values before.</summary>
    private const int MaxValues = 8;
    /// <summary>Of one name that a script sets in several places.</summary>
    internal const int MaxPlaces = 8;
    private const int MaxPlaceChars = 256;

    private static readonly char[] s_blank = [' ', '\t'];

    /// <summary>A name that first came with one of the page's requests.</summary>
    /// <param name="Values">The last cookies of that name.</param>
    /// <param name="Places">What was asked for when a new value came along: the cookie's path is one of that.</param>
    private sealed record Appeared(List<string> Values, HashSet<string> Places);

    private readonly object _lock = new();
    /// <summary>Names that came along when a page was opened. They stay others' when the cookie is gone and comes back.</summary>
    private readonly HashSet<string> _others = new(StringComparer.Ordinal);
    /// <summary>What the page before left, exactly, until a request comes without it: it is being expired, and this page may use the name.</summary>
    private readonly HashSet<string> _left = new(StringComparer.Ordinal);
    /// <summary>By what expires it, the last values the server set.</summary>
    private readonly Dictionary<string, List<string>> _set = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Appeared> _appeared = new(StringComparer.Ordinal);

    /// <param name="sent">What the browser sent when the page was opened.</param>
    /// <param name="before">Of the page this device had before, whose cookies the same answer expires.</param>
    public PageCookies(StringValues sent, PageCookies? before = null)
    {
        if (before is null)
        {
            foreach (var cookie in Split(sent)) AddOther(cookie);
            return;
        }
        lock (before._lock)
        {
            _others.UnionWith(before._others);
            foreach (var cookie in Split(sent))
                if (before.IsPages(cookie)) _left.Add(cookie);
                else AddOther(cookie);
        }
    }

    /// <summary>The same server's page is opened again: it keeps its cookies, and what came since is another program's.</summary>
    public void OpenedAgain(StringValues sent)
    {
        lock (_lock)
            foreach (var cookie in Split(sent))
                if (!IsPages(cookie)) AddOther(cookie);
    }

    /// <summary>The page's own of what the browser sent with a request for <paramref name="target"/>, or null when there are none.</summary>
    public string? Own(StringValues sent, string target)
    {
        var all = Split(sent).ToArray();
        string joined;
        lock (_lock)
        {
            _left.IntersectWith(all);
            joined = string.Join("; ", all.Where(c => Passes(c, target)).ToArray());
        }
        return joined.Length == 0 ? null : joined;
    }

    /// <summary>
    /// The server sets a cookie in its answer to <paramref name="target"/>. False when the browser must not get it: the page has ended, so
    /// the next one's answer no longer expires it, or it cannot be expired.
    /// </summary>
    public bool Sets(string setCookie, string target, CancellationToken ended)
    {
        if (CookieJar.ExpiryOf(setCookie, target) is not { } expiry) return false;
        var pair = setCookie.Split(';')[0];
        if (pair.Length > MaxCookieChars) return false;
        var at = pair.IndexOf('=');
        lock (_lock)
        {
            if (ended.IsCancellationRequested) return false;
            if (!_set.TryGetValue(expiry, out var values))
            {
                // Set to nothing, as servers do to remove one.
                if (_set.Count >= MaxCookies && _set.FirstOrDefault(s => s.Value[^1].IndexOf('=') == s.Value[^1].Length - 1).Key is { } removed) _set.Remove(removed);
                if (_set.Count >= MaxCookies) return false;
                _set[expiry] = values = [];
            }
            Remember(values, pair[..at].Trim(s_blank) + "=" + pair[(at + 1)..].Trim(s_blank));
            return true;
        }
    }

    /// <summary>
    /// What expires the page's own: exactly those its server set, and by name those that came along. When an answer cannot hold all, each
    /// name has its likeliest paths in it.
    /// </summary>
    public string[] Expiries(string host)
    {
        lock (_lock)
            return CookieJar.Fitting(_set.Keys.Concat(_appeared
                .SelectMany(a => a.Value.Places.SelectMany(place => CookieJar.Expired([a.Key], host, place).Select((line, depth) => (line, depth))))
                .OrderBy(l => l.depth).Select(l => l.line)).Distinct()).ToArray();
    }

    private bool Passes(string cookie, string target)
    {
        if (IsSet(cookie)) return true;
        var name = NameOf(cookie);
        if (_others.Contains(name) || _left.Contains(cookie) || cookie.Length > MaxCookieChars) return false;
        if (!_appeared.TryGetValue(name, out var known))
        {
            if (_appeared.Count >= MaxCookies || _others.Count >= MaxOthers || name.Length > MaxNameChars) return false;
            _appeared[name] = known = new([], new(StringComparer.Ordinal));
        }
        if (known.Values.Contains(cookie)) return true;
        Remember(known.Values, cookie);
        if (known.Places.Count < MaxPlaces) known.Places.Add(PlaceOf(target));
        return true;
    }

    private bool IsSet(string cookie) => _set.Values.Any(v => v.Contains(cookie));

    private bool IsPages(string cookie)
    {
        if (IsSet(cookie)) return true;
        var name = NameOf(cookie);
        return !_others.Contains(name) && (_appeared.ContainsKey(name) || _set.Values.Any(v => NameOf(v[0]) == name));
    }

    private void AddOther(string cookie)
    {
        if (_others.Count < MaxOthers) _others.Add(NameOf(cookie));
    }

    private static void Remember(List<string> values, string cookie)
    {
        values.Remove(cookie);
        if (values.Count >= MaxValues) values.RemoveAt(0);
        values.Add(cookie);
    }

    private static string PlaceOf(string target)
    {
        var query = target.IndexOf('?');
        var path = query < 0 ? target : target[..query];
        return path.Length > MaxPlaceChars ? path[..MaxPlaceChars] : path;
    }

    /// <summary>Empty for a cookie without a name.</summary>
    private static string NameOf(string cookie) => cookie.IndexOf('=') is var at and > 0 ? cookie[..at].TrimEnd(s_blank) : "";

    /// <summary>Never one of ours: those are nobody's here.</summary>
    private static IEnumerable<string> Split(StringValues sent) => sent
        .SelectMany(h => (h ?? "").Split(';')).Select(c => c.Trim(s_blank))
        .Where(c => c.Length > 0 && !WebPageRelay.IsOurs(c));
}
