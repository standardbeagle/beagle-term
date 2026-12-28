using System.Reflection;

namespace BeagleTerm.Utilities;

/// <summary>
/// What a BeagleTerm binary is: its version, the commit it was built from, and that commit's date.
///
/// <para>
/// The version and commit come from the informational version the SDK stamps (<c>1.2.0+&lt;full sha&gt;</c>:
/// SourceLink appends the commit of the checkout it built from). The date comes from the
/// <c>BeagleCommitDate</c> assembly metadata that <c>Directory.Build.props</c> adds when the
/// <c>BEAGLE_COMMIT_DATE</c> environment variable is set — the package scripts (<c>scripts/build.sh</c>,
/// <c>scripts/publish-windows.ps1</c>) set it from <c>git log -1 --format=%cI</c>. The commit's date and not the
/// clock's: two builds of one commit stay byte-identical, so the remote payload hash does not change and no host is
/// redeployed for a rebuild. A plain dev build has none, and then the date is unknown rather than guessed from a
/// file's modification time (a push rewrites those, so it would read as the deploy time).
/// </para>
/// </summary>
public sealed record BuildInfo(string Version, string? Commit, DateTimeOffset? CommitDate, string? Channel = null)
{
    /// <summary>The assembly metadata key the channel is stamped under (BeagleTerm.csproj); only the window's assembly has one.</summary>
    public const string ChannelMetadataKey = "BeagleBuildChannel";

    /// <summary>
    /// A build that follows main (<c>scripts/push-windows.sh</c>). Its version is that of the last release, so a public
    /// release can look newer than it is: it is never offered one.
    /// </summary>
    public bool IsDevelopment => Channel == "development";

    /// <summary>The assembly metadata key the commit date is stamped under.</summary>
    public const string CommitDateMetadataKey = "BeagleCommitDate";

    /// <summary>The first seven characters of the commit, or null when the build carries none.</summary>
    public string? ShortCommit => Commit is { Length: > 7 } c ? c[..7] : Commit;

    /// <summary>The build of <paramref name="assembly"/>.</summary>
    public static BuildInfo Of(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string? Stamped(string key) => metadata.FirstOrDefault(a => a.Key == key)?.Value;
        return Parse(informational ?? assembly.GetName().Version?.ToString(), Stamped(CommitDateMetadataKey))
            with { Channel = Stamped(ChannelMetadataKey) };
    }

    /// <summary>
    /// Splits an informational version into version and commit. A suffix after <c>+</c> is a commit only when it is
    /// 7-40 hex digits (SourceLink's form); anything else stays part of the version and the commit is unknown.
    /// </summary>
    public static BuildInfo Parse(string? informationalVersion, string? commitDate)
    {
        var raw = string.IsNullOrWhiteSpace(informationalVersion) ? "unknown" : informationalVersion.Trim();
        string version = raw;
        string? commit = null;
        var plus = raw.IndexOf('+');
        if (plus > 0)
        {
            var suffix = raw[(plus + 1)..];
            // SourceLink may append more metadata after a dot (`+sha.dirty` from some tools): the commit is the first part.
            var dot = suffix.IndexOf('.');
            var candidate = (dot >= 0 ? suffix[..dot] : suffix).ToLowerInvariant();
            if (IsCommit(candidate))
            {
                version = raw[..plus];
                commit = candidate;
            }
        }
        DateTimeOffset? at = DateTimeOffset.TryParse(commitDate, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed.ToUniversalTime() : null;
        return new BuildInfo(version, commit, at);
    }

    /// <summary>7-40 lowercase or uppercase hex digits.</summary>
    public static bool IsCommit(string? s) =>
        s is { Length: >= 7 and <= 40 } && s.All(Uri.IsHexDigit);

    /// <summary>Whether two commits name the same one (either may be abbreviated).</summary>
    public static bool SameCommit(string? a, string? b)
    {
        if (!IsCommit(a) || !IsCommit(b)) return false;
        var x = a!.ToLowerInvariant();
        var y = b!.ToLowerInvariant();
        return x.Length <= y.Length ? y.StartsWith(x, StringComparison.Ordinal) : x.StartsWith(y, StringComparison.Ordinal);
    }

    /// <summary>The wire shape: <c>{version, commit, shortCommit, commitDate, channel}</c>.</summary>
    public object ToWire() => new
    {
        version = Version,
        commit = Commit,
        shortCommit = ShortCommit,
        commitDate = CommitDate?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        channel = Channel,
    };
}
