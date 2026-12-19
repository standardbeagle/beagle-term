using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace BeagleTerm.Telemetry;

/// <summary>
/// The <c>app</c> object of a batch: which build, on what kind of machine. Every value is reduced to
/// a closed set before it gets here, so a machine's name, its exact OS build or a version string
/// carrying a commit hash cannot pass through.
/// </summary>
public sealed record AppFacts(string Version, string Channel, string Install, string Os, string OsVersion, string Arch)
{
    private static readonly Regex VersionShape = new(
        @"^(?<core>[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,5})(-(?<tag>alpha|beta|rc|preview|dev)(\.(?<n>[0-9]{1,4}))?)?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// <c>1.4.2</c>, <c>1.5.0-beta.3</c>; anything after (a <c>+sha</c>, an unknown pre-release word)
    /// is cut. A version that does not start like one is <c>0.0.0-dev</c>.
    /// </summary>
    public static string NormalizeVersion(string? informational)
    {
        var m = VersionShape.Match(informational ?? "");
        if (!m.Success) return "0.0.0-dev";
        var v = m.Groups["core"].Value;
        if (m.Groups["tag"].Success)
        {
            v += "-" + m.Groups["tag"].Value.ToLowerInvariant();
            if (m.Groups["n"].Success) v += "." + m.Groups["n"].Value;
        }
        return v;
    }

    /// <summary>stable for a plain release, beta for a pre-release tag, dev for an unstamped build.</summary>
    public static string ChannelOf(string normalizedVersion, bool releaseBuild) =>
        !releaseBuild || normalizedVersion.EndsWith("-dev", StringComparison.Ordinal) ? "dev"
        : normalizedVersion.Contains('-') ? "beta" : "stable";

    public static string OsFamily() =>
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsMacOS() ? "macos"
        : "other";

    /// <summary>
    /// windows-10 / windows-11 (build 22000 and later is 11), linux-&lt;kernel major&gt;, macos-&lt;major&gt;.
    /// Never the build number or the distribution.
    /// </summary>
    public static string OsVersionBucket(string family, Version? osVersion)
    {
        if (osVersion is null) return "other";
        return family switch
        {
            "windows" => osVersion.Major == 10 ? (osVersion.Build >= 22000 ? "windows-11" : "windows-10") : "windows-other",
            "linux" => osVersion.Major is > 0 and < 100 ? $"linux-{osVersion.Major}" : "linux-other",
            "macos" => osVersion.Major is > 0 and < 100 ? $"macos-{osVersion.Major}" : "macos-other",
            _ => "other",
        };
    }

    public static string ArchOf(Architecture arch) => arch switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        _ => "other",
    };

    /// <summary>The facts of this process. <paramref name="install"/> is the caller's knowledge (installer, portable, …).</summary>
    public static AppFacts ForThisProcess(string? informationalVersion, bool releaseBuild, string install)
    {
        var version = NormalizeVersion(informationalVersion);
        var os = OsFamily();
        return new AppFacts(
            version,
            ChannelOf(version, releaseBuild),
            install is "installer" or "portable" or "package" or "source" ? install : "source",
            os,
            OsVersionBucket(os, Environment.OSVersion.Version),
            ArchOf(RuntimeInformation.OSArchitecture));
    }

    /// <summary>The leading number of the version: a "No" is asked again at most once per major.</summary>
    public int Major => int.TryParse(Version.Split('.')[0], out var m) ? m : 0;
}
