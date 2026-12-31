using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.App.ClaudeAccounts;

/// <summary>A browser profile: its folder under the browser's data, and the name its own menu shows.</summary>
internal sealed record BrowserProfile(string Dir, string Name);

/// <summary>A Chromium browser on this computer.</summary>
internal sealed record ProfileBrowser(string Id, string Label, string Executable, string UserData);

/// <summary>
/// The Chromium browsers of the computer the window is on, their profiles, and opening a page in one. Of a browser's
/// data it reads each profile's folder and name out of <c>Local State</c> (<see cref="ProfileNames"/>) and nothing else.
/// </summary>
internal static partial class ChromiumProfiles
{
    private const long MaxLocalStateBytes = 64L * 1024 * 1024;

    /// <summary>E2E: <c>&lt;executable&gt;|&lt;user data dir&gt;</c>, a stand-in browser. Ignored by the installed app (the default instance).</summary>
    internal const string TestBrowserVariable = "BEAGLE_E2E_PROFILE_BROWSER";

    public static IReadOnlyList<ProfileBrowser> Installed()
    {
        if (TestBrowser() is { } fake) return [fake];
        return [.. Known().Where(b => File.Exists(b.Executable) && Directory.Exists(b.UserData))
            .GroupBy(b => b.Id).Select(g => g.First())];
    }

    private static ProfileBrowser? TestBrowser() =>
        !Utilities.BeagleTermPaths.IsDefaultInstance && Environment.GetEnvironmentVariable(TestBrowserVariable)?.Split('|') is [var exe, var data]
            ? new("chrome", "Chrome", exe, data) : null;

    /// <summary>In the browser the user opens links with, whichever profile that is.</summary>
    public static void OpenDefault(string url)
    {
        if (TestBrowser() is { } fake) Open(fake, "the default browser", url);
        else Browser.SystemBrowser.Open(url);
    }

    private static IEnumerable<ProfileBrowser> Known()
    {
        static string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var home = Folder(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var local = Folder(Environment.SpecialFolder.LocalApplicationData);
            string[] roots = [Folder(Environment.SpecialFolder.ProgramFiles), Folder(Environment.SpecialFolder.ProgramFilesX86), local];
            foreach (var (id, label, app, exe) in new[]
                     {
                         ("chrome", "Chrome", @"Google\Chrome", "chrome.exe"), ("edge", "Edge", @"Microsoft\Edge", "msedge.exe"),
                         ("brave", "Brave", @"BraveSoftware\Brave-Browser", "brave.exe"),
                     })
                foreach (var root in roots)
                    yield return new(id, label, Path.Combine(root, app, "Application", exe), Path.Combine(local, app, "User Data"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            var support = Path.Combine(home, "Library", "Application Support");
            foreach (var (id, label, app, data) in new[]
                     {
                         ("chrome", "Chrome", "Google Chrome", "Google/Chrome"), ("edge", "Edge", "Microsoft Edge", "Microsoft Edge"),
                         ("brave", "Brave", "Brave Browser", "BraveSoftware/Brave-Browser"),
                     })
                yield return new(id, label, $"/Applications/{app}.app/Contents/MacOS/{app}", Path.Combine(support, data));
        }
        else
        {
            var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
            foreach (var (id, label, exe, data) in new[]
                     {
                         ("chrome", "Chrome", "google-chrome", "google-chrome"), ("chrome", "Chrome", "google-chrome-stable", "google-chrome"),
                         ("chromium", "Chromium", "chromium", "chromium"), ("edge", "Edge", "microsoft-edge", "microsoft-edge"),
                         ("brave", "Brave", "brave-browser", "BraveSoftware/Brave-Browser"),
                     })
                foreach (var dir in path)
                    yield return new(id, label, Path.Combine(dir, exe), Path.Combine(home, ".config", data));
        }
    }

    public static IReadOnlyList<BrowserProfile> Profiles(ProfileBrowser browser)
    {
        try
        {
            var file = new FileInfo(Path.Combine(browser.UserData, "Local State"));
            if (!file.Exists || file.Length > MaxLocalStateBytes) return [];
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[file.Length];
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return ProfileNames(bytes.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>
    /// <c>profile.info_cache.&lt;folder&gt;.name</c>, read token by token: the file also holds the signed-in addresses and
    /// more, and every other value is skipped without becoming a string.
    /// </summary>
    internal static IReadOnlyList<BrowserProfile> ProfileNames(ReadOnlySpan<byte> localState)
    {
        var profiles = new List<BrowserProfile>();
        var json = new Utf8JsonReader(localState);
        if (!json.Read() || json.TokenType != JsonTokenType.StartObject || !Enter(ref json, "profile") || !Enter(ref json, "info_cache")) return profiles;
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            var dir = json.GetString()!;
            json.Read();
            if (json.TokenType != JsonTokenType.StartObject) { json.Skip(); continue; }
            string? name = null;
            while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
            {
                var isName = json.ValueTextEquals("name"u8);
                json.Read();
                if (isName && json.TokenType == JsonTokenType.String) name = json.GetString();
                else json.Skip();
            }
            if (IsProfileDir(dir)) profiles.Add(new(dir, string.IsNullOrWhiteSpace(name) ? dir : name));
        }
        return [.. profiles.OrderBy(p => p.Dir == "Default" ? 0 : 1).ThenBy(p => p.Dir.Length).ThenBy(p => p.Dir, StringComparer.Ordinal)];
    }

    /// <summary>From inside an object, to inside its property <paramref name="name"/>.</summary>
    private static bool Enter(ref Utf8JsonReader json, string name)
    {
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            var here = json.ValueTextEquals(name);
            json.Read();
            if (here) return json.TokenType == JsonTokenType.StartObject;
            json.Skip();
        }
        return false;
    }

    internal static bool IsProfileDir(string? dir) => dir is not null && ProfileDir().IsMatch(dir);

    [GeneratedRegex(@"\A(?:Default|Profile [1-9][0-9]{0,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileDir();

    /// <summary>A profile folder the browser has not used; it makes the profile when it is first opened there.</summary>
    public static string NewProfileDir(ProfileBrowser browser)
    {
        var known = Profiles(browser).Select(p => p.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var n = 1; ; n++)
            if (!known.Contains($"Profile {n}") && !Directory.Exists(Path.Combine(browser.UserData, $"Profile {n}"))) return $"Profile {n}";
    }

    /// <summary>Opens <paramref name="url"/> in one profile. A running browser gets a new tab in that profile's window.</summary>
    public static void Open(ProfileBrowser browser, string profileDir, string url)
    {
        if (!IsProfileDir(profileDir)) throw new ArgumentException("Not a browser profile", nameof(profileDir));
        if (Browser.BrowserMessageHandler.ExternalUrl(url) is not { } page) throw new ArgumentException("Not a web address", nameof(url));
        var psi = new ProcessStartInfo(browser.Executable) { UseShellExecute = false };
        psi.ArgumentList.Add($"--profile-directory={profileDir}");
        psi.ArgumentList.Add(page);
        Process.Start(psi)?.Dispose();
    }
}
