using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using BeagleTerm.Networking;

namespace BeagleTerm.App.Updates;

/// <summary>
/// Update notice for a Linux or macOS install (the release archive, installed by <c>scripts/install.sh</c>), which
/// has no Velopack package and cannot update itself in place. It reads the public releases list, and when a newer
/// release carries this platform's archive it reports that release; the page then shows the installer one-liner
/// (<see cref="ManualUpgradeCommand"/>), since re-running it upgrades in place. It never downloads or applies.
/// <para>
/// A stable install is offered stable releases only; a prerelease install is offered prereleases too (it chose the
/// beta). <c>BEAGLE_UPDATE_API_URL</c> overrides the list's URL.
/// </para>
/// </summary>
internal sealed class ReleaseListUpdateEngine : IUpdateEngine
{
    public const string DefaultApiUrl = "https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=20";
    public const string InstallCommand = "curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh";

    private readonly HttpClient _http;
    private readonly string _apiUrl;
    private readonly string? _assetName;

    public ReleaseListUpdateEngine(bool isInstalled, string currentVersion, string? assetName, string? apiUrl = null, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SystemProxyHandler());
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BeagleTerm-update-check");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _apiUrl = string.IsNullOrWhiteSpace(apiUrl) ? DefaultApiUrl : apiUrl;
        _assetName = assetName;
        CurrentVersion = currentVersion;
        IsInstalled = isInstalled && assetName is not null && SemVer.TryParse(currentVersion, out _);
    }

    /// <summary>The engine for this process: its version, its platform's archive, and whether it runs from a package.</summary>
    public static ReleaseListUpdateEngine ForThisProcess()
    {
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        var plus = version.IndexOf('+');
        if (plus >= 0) version = version[..plus];
        return new ReleaseListUpdateEngine(
            IsPackagedInstall(AppContext.BaseDirectory, Directory.Exists),
            version,
            ArchiveFor(RuntimeInformation.IsOSPlatform(OSPlatform.OSX), RuntimeInformation.OSArchitecture),
            Environment.GetEnvironmentVariable("BEAGLE_UPDATE_API_URL"));
    }

    /// <summary>
    /// A package directory (the session server beside the app), not a dev tree (where LocalSessionBridge finds the
    /// server in the sibling project's bin): only an install has anything to upgrade.
    /// </summary>
    internal static bool IsPackagedInstall(string baseDir, Func<string, bool> directoryExists)
    {
        if (!File.Exists(Path.Combine(baseDir, "BeagleTerm.SessionServer.dll"))) return false;
        var devBin = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "BeagleTerm.SessionServer", "bin"));
        return !directoryExists(devBin);
    }

    /// <summary>This platform's release archive, or null where there is none (Linux arm64, for one).</summary>
    internal static string? ArchiveFor(bool macOS, Architecture arch) => (macOS, arch) switch
    {
        (false, Architecture.X64) => "BeagleTerm-linux-x64.tar.gz",
        (true, Architecture.Arm64) => "BeagleTerm-osx-arm64.tar.gz",
        (true, Architecture.X64) => "BeagleTerm-osx-x64.tar.gz",
        _ => null,
    };

    public bool IsInstalled { get; }
    public string CurrentVersion { get; }
    public string? ManualUpgradeCommand => InstallCommand;

    public async Task<UpdateOffer?> CheckAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(_apiUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return PickOffer(json, CurrentVersion, _assetName);
    }

    /// <summary>
    /// The newest release in <paramref name="json"/> (GitHub's releases list) that is not a draft, carries
    /// <paramref name="assetName"/>, is newer than <paramref name="current"/>, and is a stable release unless
    /// <paramref name="current"/> is itself a prerelease. Null when there is none.
    /// </summary>
    internal static UpdateOffer? PickOffer(string json, string current, string? assetName)
    {
        if (assetName is null || !SemVer.TryParse(current, out var cur)) return null;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        SemVer? best = null;
        string? bestNotes = null;
        long bestSize = 0;
        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.ValueKind != JsonValueKind.Object) continue;
            if (rel.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
            if (!rel.TryGetProperty("tag_name", out var tag) || tag.GetString() is not { } tagName) continue;
            if (!SemVer.TryParse(tagName.TrimStart('v', 'V'), out var v)) continue;
            if (v.IsPrerelease && !cur.IsPrerelease) continue;
            if (v.CompareTo(cur) <= 0 || (best is not null && v.CompareTo(best) <= 0)) continue;

            long? size = null;
            if (rel.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                foreach (var a in assets.EnumerateArray())
                    if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n) && n.GetString() == assetName)
                        size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
            if (size is null) continue;

            best = v;
            bestSize = size.Value;
            bestNotes = rel.TryGetProperty("body", out var b) ? b.GetString() : null;
        }
        return best is null ? null : new UpdateOffer(best.ToString(), bestNotes, bestSize, best);
    }

    public Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct) =>
        throw new NotSupportedException("This install upgrades by re-running the installer.");

    public void ApplyAndRestart(UpdateOffer offer) =>
        throw new NotSupportedException("This install upgrades by re-running the installer.");
}

/// <summary>Semantic version (X.Y.Z[-pre]); build metadata ignored. Prerelease identifiers compare per SemVer 2.0.</summary>
internal sealed record SemVer(int Major, int Minor, int Patch, string[] Pre) : IComparable<SemVer>
{
    public bool IsPrerelease => Pre.Length > 0;

    public static bool TryParse(string? text, out SemVer version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        var pre = dash >= 0 ? s[(dash + 1)..].Split('.') : [];
        var parts = core.Split('.');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], out var a) || !int.TryParse(parts[1], out var b) || !int.TryParse(parts[2], out var c)) return false;
        if (pre.Any(p => p.Length == 0)) return false;
        version = new SemVer(a, b, c, pre);
        return true;
    }

    public int CompareTo(SemVer? other)
    {
        if (other is null) return 1;
        var c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        if (Pre.Length == 0 || other.Pre.Length == 0) return other.Pre.Length.CompareTo(Pre.Length) switch { > 0 => 1, < 0 => -1, _ => 0 };
        for (var i = 0; i < Math.Min(Pre.Length, other.Pre.Length); i++)
        {
            var an = int.TryParse(Pre[i], out var ai);
            var bn = int.TryParse(other.Pre[i], out var bi);
            c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(Pre[i], other.Pre[i]);
            if (c != 0) return Math.Sign(c);
        }
        return Pre.Length.CompareTo(other.Pre.Length);
    }

    public override string ToString() => Pre.Length == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{string.Join('.', Pre)}";
}
