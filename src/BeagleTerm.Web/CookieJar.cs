using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace BeagleTerm.Web;

/// <summary>
/// The way back from too many cookies. Cookies ignore ports, so a dev server's page fills the jar the app is sent too, and nothing in a
/// browser prevents it. A server that only refuses such a request (Kestrel's 431, before any of our code) locks the phone out for good:
/// the browser sends the same cookies the next time. So both listeners read more than a browser sends
/// (<see cref="MaxHeaderBytes"/>), and over <see cref="MaxCookieChars"/> answer nothing but "these cookies are gone", and the page loads again.
/// The app then signs in with its key, which is no cookie.
/// </summary>
internal static class CookieJar
{
    /// <summary>What a listener reads of one request's headers: more than the 180 cookies of 4 KB a browser keeps for a site.</summary>
    internal const int MaxHeaderBytes = 1024 * 1024;

    /// <summary>More than this in one request, and the cookies are thrown away.</summary>
    internal const int MaxCookieChars = 16 * 1024;

    /// <summary>What one answer says at most: a browser takes 256 KB of headers. Of too many cookies, what is left over goes with the next load.</summary>
    internal const int MaxAnswerChars = 128 * 1024;

    /// <summary>Paths a cookie is expired for, the shortest first. The browser names the path, before any sign-in.</summary>
    internal const int MaxPaths = 32;

    private const int LoadAgainSeconds = 2;

    internal static bool IsTooFull(StringValues cookies)
    {
        var length = 0;
        foreach (var header in cookies) length += header?.Length ?? 0;
        return length > MaxCookieChars;
    }

    /// <summary>The whole answer to a request with too many cookies. The caller has checked the host and who asked.</summary>
    internal static Task EmptyAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        // Never "storage": the phone's key is there.
        headers["Clear-Site-Data"] = "\"cookies\"";
        var names = context.Request.Headers.Cookie.SelectMany(h => (h ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(c => c.IndexOf('=') is var at and > 0 ? c[..at] : "");
        headers.SetCookie = Fitting(Expired(names, context.Request.Host.Host,
            context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "/")).ToArray();
        return WebPageRelay.SayAsync(context, 431, "Too many cookies",
            "A page opened from your computer stored more cookies than fit. They are being removed, and this page loads again by itself. "
            + "If you still see this in a minute, remove this address's website data in the browser's settings.", null, LoadAgainSeconds);
    }

    /// <summary>
    /// What expires the cookies of these names, for a browser that does not know <c>Clear-Site-Data</c> or must not be told it. A request
    /// does not say which path or domain a cookie was set for, so each name is expired for every one that reaches <paramref name="target"/>;
    /// the likeliest first, as an answer has a size (<see cref="Fitting"/>).
    /// </summary>
    /// <param name="cookieNames">Empty for the cookie without a name.</param>
    internal static IEnumerable<string> Expired(IEnumerable<string> cookieNames, string host, string target)
    {
        // A cookie without a name is only replaced by another without one, and that needs a value.
        var names = cookieNames.Where(n => !n.Any(char.IsControl)).Distinct(StringComparer.Ordinal).Select(n => n.Length == 0 ? "=x" : n + "=").ToArray();
        // Such a name is only taken for the whole address, without a domain: the first round has them, and the others do not look at them.
        var elsewhere = names.Where(n => !n.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var path in Paths(target).Take(MaxPaths))
            foreach (var domain in Domains(host))
                foreach (var name in path == "/" && domain.Length == 0 ? names : elsewhere)
                    yield return $"{name}; Path={path}{domain}; Max-Age=0; Secure";
    }

    /// <summary>As many as one answer may say.</summary>
    internal static IEnumerable<string> Fitting(IEnumerable<string> setCookies)
    {
        var left = MaxAnswerChars;
        return setCookies.TakeWhile(line => (left -= line.Length + "Set-Cookie: \r\n".Length) >= 0);
    }

    /// <summary>
    /// What expires a cookie that an answer to <paramref name="target"/> sets, and no other; null for one without a
    /// name, and for one whose name, path or domain is too long or cannot be said. Without a path it has the directory of what was asked for (RFC 6265, 5.1.4).
    /// </summary>
    internal static string? ExpiryOf(string setCookie, string target)
    {
        // Read as a browser reads it: only blanks do not count, and the last of several attributes holds, also one without a value.
        char[] blank = [' ', '\t'];
        var parts = setCookie.Split(';');
        var at = parts[0].IndexOf('=');
        if (at <= 0) return null;
        string? Said(string attribute) => parts.Skip(1).Select(p => (Part: p, At: p.IndexOf('=')))
            .Where(p => (p.At < 0 ? p.Part : p.Part[..p.At]).Trim(blank).Equals(attribute, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.At < 0 ? "" : p.Part[(p.At + 1)..].Trim(blank)).LastOrDefault();
        var path = Said("path");
        if (path is null || !path.StartsWith('/'))
        {
            var asked = target.Split('?')[0];
            path = asked.LastIndexOf('/') is var last and > 0 ? asked[..last] : "/";
        }
        var name = parts[0][..at].Trim(blank);
        var domain = Said("domain") is { Length: > 0 } d ? d : null;
        if (path.Length > 256 || path.Any(c => c is <= ' ' or > '~') || name.Length is 0 or > PageCookies.MaxNameChars || name.Any(char.IsControl)
            || domain is { Length: > 253 } || domain?.Any(c => c is <= ' ' or > '~') == true) return null;
        return $"{name}=; Path={path}{(domain is null ? "" : "; Domain=" + domain)}; Max-Age=0; Secure";
    }

    /// <summary>Every path a cookie sent to this one can have: <c>/a/b</c> gives <c>/</c>, <c>/a</c>, <c>/a/</c>, <c>/a/b</c>.</summary>
    private static IEnumerable<string> Paths(string target)
    {
        yield return "/";
        var query = target.IndexOf('?');
        var path = query < 0 ? target : target[..query];
        if (!path.StartsWith('/')) yield break;
        for (var i = 1; i < path.Length; i++)
        {
            // Not one an attribute can hold; nothing after it can be named either.
            if (path[i] is ';' or <= ' ' or > '~') yield break;
            if (path[i] == '/')
            {
                if (path[i - 1] != '/') yield return path[..i];
                yield return path[..(i + 1)];
            }
            else if (i == path.Length - 1) yield return path;
        }
    }

    /// <summary>None (this address alone), the host's name, and each name above it that is not a whole top-level domain.</summary>
    private static IEnumerable<string> Domains(string host)
    {
        yield return "";
        if (System.Net.IPAddress.TryParse(host, out _)) yield break;
        for (var name = host; name.Contains('.'); name = name[(name.IndexOf('.') + 1)..])
            yield return "; Domain=" + name;
    }
}
