using System.Text.Json;
using BeagleTerm.App.ClaudeAccounts;

namespace BeagleTerm.App.Browser;

/// <summary>
/// Which browser profile of this computer web pages open in: the user's choice (<see cref="PreferenceKey"/>, written by the
/// window), or the system's default browser while there is none. A chosen profile that is gone is an error the user sees,
/// never another profile: the page may be a sign-in, and would sign in somebody else.
/// </summary>
internal sealed class LinkBrowserProfile(Func<string?> stored, IProfileBrowsers browsers)
{
    /// <summary>The window's <c>browser.profile</c> preference: a JSON string, <c>&lt;browser id&gt;|&lt;profile folder&gt;</c>.</summary>
    internal const string PreferenceKey = "pref.browser.profile";

    /// <summary>The profile's browser or folder is not on this computer any more.</summary>
    internal sealed class GoneException() : Exception("The chosen browser profile is not on this computer");

    /// <summary>Every profile there is to choose, as the window shows them.</summary>
    public IReadOnlyList<Dictionary<string, object?>> Choices() =>
        [.. browsers.Installed().SelectMany(b => browsers.Profiles(b).Select(p => new Dictionary<string, object?>
        {
            ["value"] = $"{b.Id}|{p.Dir}", ["browser"] = b.Label, ["name"] = p.Name,
        }))];

    /// <summary>Opens a web address in the chosen profile; false when none is chosen.</summary>
    public bool TryOpen(string url)
    {
        if (Chosen(stored()) is not [var id, var dir]) return false;
        if (browsers.Installed().FirstOrDefault(b => b.Id == id) is not { } browser || browsers.Profiles(browser).All(p => p.Dir != dir))
            throw new GoneException();
        browsers.Open(browser, dir, url);
        return true;
    }

    /// <summary>Browser and folder of a stored choice; null for none, and for what is not one.</summary>
    private static string[]? Chosen(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        string? value;
        try { value = JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return null; }
        return value?.Split('|') is [{ Length: > 0 }, var dir] parts && ChromiumProfiles.IsProfileDir(dir) ? parts : null;
    }
}
