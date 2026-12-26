using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// Something only the user can do, at a place outside BeagleTerm, while others wait for it (a release to approve, a sign-in, a
/// permission): <see cref="Url"/> is the place. It stands above everything in every window and on the phone until it is done
/// (<see cref="PostStore.ErrandWaits"/>), or says that it <see cref="Failed"/> or <see cref="RanOut"/>.
/// </summary>
/// <param name="Until">When it can no longer be done; null when nobody said.</param>
/// <param name="Watched">The place says itself how it stands (<see cref="ErrandWatch"/>), so the user need not say that it is done.</param>
/// <param name="Asked">The place was seen waiting for the user: when it stops doing so, they have done it.</param>
/// <param name="ToRun">It was asked by "Approve and run", which leaves no review: the run goes on once it was given.</param>
/// <param name="Attempt">Which attempt of the run was looked at; one that runs again asks again.</param>
/// <param name="Reviews">How many reviews the run had when it was first seen waiting: only a later one is about this approval.</param>
/// <param name="Said">In a few words, how it ended.</param>
internal sealed partial record PostErrand(string Url, DateTime? Until = null, string State = PostErrand.Waiting, bool Watched = false,
    bool Asked = false, string? Said = null, int? Attempt = null, bool ToRun = false, int Reviews = 0)
{
    /// <summary>Whether the place will say that it is done. Before it was seen waiting for the user, they may say so themselves.</summary>
    internal bool Tells => Watched && Asked;

    internal const string Waiting = "waiting";
    internal const string Failed = "failed";
    internal const string RanOut = "ran-out";

    internal const int MaxUrlChars = 2048;

    /// <summary>The run of a GitHub workflow at <see cref="Url"/>, whose approval can be looked up; null for any other place.</summary>
    internal (string Repo, string Run)? GitHubRun() =>
        Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Host == "github.com" && RunPath().Match(u.AbsolutePath) is { Success: true } m
            ? (m.Groups["repo"].Value, m.Groups["run"].Value) : null;

    /// <summary><c>errand: {url, until?}</c> of <c>notice.post</c>; null with an <paramref name="error"/> when it is not one.</summary>
    internal static PostErrand? Parse(JsonElement? raw, DateTime now, out string? error)
    {
        error = null;
        if (raw is not { ValueKind: not JsonValueKind.Null } el) return null;
        string? S(string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (el.ValueKind != JsonValueKind.Object) { error = "errand is {url, until}"; return null; }
        // https, and no name before the host: the button says where it goes by the host.
        if (S("url") is not { Length: <= MaxUrlChars } url || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || u.UserInfo.Length > 0 || u.Host.Length == 0)
        {
            error = "errand.url is the https address where the user does it";
            return null;
        }
        DateTime? until = null;
        if (el.TryGetProperty("until", out var said) && said.ValueKind != JsonValueKind.Null)
        {
            if (S("until") is not { } text || !DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at) || at.UtcDateTime <= now)
            {
                error = "errand.until is a time ahead (ISO 8601 with its offset)";
                return null;
            }
            until = at.UtcDateTime;
        }
        return new PostErrand(u.AbsoluteUri, until);
    }

    [GeneratedRegex(@"^/(?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/actions/runs/(?<run>[0-9]{1,20})(/.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex RunPath();
}
