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

    private readonly object _lock = new();
    /// <summary>Names that came along when the page was opened.</summary>
    private readonly HashSet<string> _others = new(StringComparer.Ordinal);
    /// <summary>What the page before left, exactly: it is being expired, and this page may use the name for its own.</summary>
    private readonly HashSet<string> _left = new(StringComparer.Ordinal);
    /// <summary>By what expires it, the cookie the server set.</summary>
    private readonly Dictionary<string, string> _set = new(StringComparer.Ordinal);
    /// <summary>By name, what was asked for when it first came along: its path is one of that.</summary>
    private readonly Dictionary<string, string> _appeared = new(StringComparer.Ordinal);

    /// <param name="sent">What the browser sent when the page was opened.</param>
    /// <param name="before">Of the page this device had before, whose cookies the same answer expires.</param>
    public PageCookies(StringValues sent, PageCookies? before = null)
    {
        foreach (var cookie in Split(sent))
            if (before?.Has(cookie) == true) _left.Add(cookie);
            else _others.Add(NameOf(cookie));
    }

    /// <summary>The same server's page is opened again: it keeps its cookies, and what came since is another program's.</summary>
    public void OpenedAgain(StringValues sent)
    {
        lock (_lock)
        {
            // Judged by what was known until now: a name that was another program's does not become the page's here.
            var others = Split(sent).Where(c => !IsPages(c)).Select(NameOf).ToArray();
            _others.Clear();
            _others.UnionWith(others);
        }
    }

    /// <summary>The page's own of what the browser sent with a request for <paramref name="target"/>, or null when there are none.</summary>
    public string? Own(StringValues sent, string target)
    {
        string joined;
        lock (_lock) joined = string.Join("; ", Split(sent).Where(c => Passes(c, target)).ToArray());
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
        var at = pair.IndexOf('=');
        lock (_lock)
        {
            if (ended.IsCancellationRequested || (_set.Count >= MaxCookies && !_set.ContainsKey(expiry))) return false;
            _set[expiry] = pair[..at].Trim() + "=" + pair[(at + 1)..].Trim();
            return true;
        }
    }

    /// <summary>What expires the page's own: exactly those its server set, and by name those that came along.</summary>
    public string[] Expiries(string host)
    {
        lock (_lock)
            return CookieJar.Fitting(_set.Keys.Concat(_appeared.GroupBy(a => a.Value, a => a.Key)
                .SelectMany(names => CookieJar.Expired(names, host, names.Key))).Distinct()).ToArray();
    }

    private bool Passes(string cookie, string target)
    {
        if (_set.ContainsValue(cookie)) return true;
        var name = NameOf(cookie);
        if (_others.Contains(name) || _left.Contains(cookie)) return false;
        if (_appeared.ContainsKey(name)) return true;
        if (_appeared.Count >= MaxCookies || name.Length > MaxNameChars) return false;
        _appeared[name] = target;
        return true;
    }

    private bool Has(string cookie)
    {
        lock (_lock) return IsPages(cookie);
    }

    private bool IsPages(string cookie)
    {
        if (_set.ContainsValue(cookie)) return true;
        var name = NameOf(cookie);
        return !_others.Contains(name) && (_appeared.ContainsKey(name) || _set.Values.Any(c => NameOf(c) == name));
    }

    /// <summary>Empty for a cookie without a name.</summary>
    private static string NameOf(string cookie) => cookie.IndexOf('=') is var at and > 0 ? cookie[..at].TrimEnd() : "";

    /// <summary>Never one of ours: those are nobody's here.</summary>
    private static IEnumerable<string> Split(StringValues sent) => sent
        .SelectMany(h => (h ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .Where(c => !WebPageRelay.IsOurs(c));
}
