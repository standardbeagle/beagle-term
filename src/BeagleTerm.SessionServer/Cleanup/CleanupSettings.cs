using System.Globalization;
using System.IO.Enumeration;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Settings;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>A folder that is cleaned up. <paramref name="Only"/>: of what is in it only the names that fit this pattern; null for all.</summary>
internal sealed record CleanupFolder(string Path, string? Only = null);

/// <summary>What is never touched, and why.</summary>
/// <param name="What">A Claude thread's id, or a path, which may hold <c>*</c> and <c>?</c> and covers what is under it.</param>
internal sealed record CleanupKeep(string What, string Why)
{
    /// <summary>Whether the line may mean this path: the path and the reason are told apart by a space, and a path can hold one.</summary>
    public bool MayName(string path) => path.Length > What.Length && $"{What} {Why}" is var line && line.StartsWith(path, StringComparison.Ordinal)
        && (line.Length == path.Length || line[path.Length] is ' ' or '/');
}

/// <summary>
/// What is cleaned up on this host and after how long, from <c>cleanup.kdl</c> in the data folder (docs/features/disk-cleanup.md). A
/// changed file counts at once (<see cref="SettingsFile{T}"/>). Without one it is the system's temporary folder and Claude's
/// transcripts. No age is a day or more unless the file says so: what is left should be gone the day it is left.
/// </summary>
internal sealed record CleanupSettings
{
    internal const string FileName = "cleanup.kdl";
    internal const int MaxEntries = 500;
    internal const int LeastHours = 1, MostHours = 90 * 24;

    public IReadOnlyList<CleanupFolder> Folders { get; init; } = [new(Path.TrimEndingDirectorySeparator(Path.GetTempPath()))];
    public IReadOnlyList<CleanupKeep> Keep { get; init; } = [];

    /// <summary>Folders in those that are caches in use: judged file by file, by their own age.</summary>
    public IReadOnlyList<string> Caches { get; init; } = ["node-compile-cache", "playwright-transform-cache-*"];

    /// <summary>A file in a temporary folder that says which process it belongs to (<see cref="FolderOwner"/>).</summary>
    public IReadOnlyList<string> OwnerFiles { get; init; } = ["owner.json", "owner"];

    public bool Transcripts { get; init; } = true;
    public TimeSpan TranscriptIdle { get; init; } = TimeSpan.FromHours(20);
    /// <summary>How long an original is kept, to be put back.</summary>
    public TimeSpan OriginalKept { get; init; } = TimeSpan.FromHours(12);
    public TimeSpan FolderIdle { get; init; } = TimeSpan.FromHours(12);
    public TimeSpan CacheIdle { get; init; } = TimeSpan.FromHours(20);
    /// <summary>When the disk is this full, by size or by number of files, <see cref="FullIdle"/> stands for the two ages of temporary folders.</summary>
    public int FullPercent { get; init; } = 75;
    public TimeSpan FullIdle { get; init; } = TimeSpan.FromHours(3);

    /// <summary>A file with a mistake in it at the start: what it meant to keep is not known.</summary>
    public bool Broken { get; init; }

    // A record compares lists by reference; the settings file asks whether the values are others.
    public bool Equals(CleanupSettings? other) => other is not null && ToString() == other.ToString();
    public override int GetHashCode() => ToString().GetHashCode(StringComparison.Ordinal);

    public override string ToString() => string.Join("; ", [
        .. Folders.Select(f => $"folder {f.Path} {f.Only}"), .. Keep.Select(k => $"keep {k.What} {k.Why}"), $"cache {string.Join(' ', Caches)}",
        $"owner-file {string.Join(' ', OwnerFiles)}", $"transcripts {Transcripts}", $"{TranscriptIdle} {OriginalKept} {FolderIdle} {CacheIdle} {FullPercent} {FullIdle} {Broken}"]);

    internal static SettingsFile<CleanupSettings> In(string directory, Action<string> log) =>
        new(Path.Combine(directory, FileName), () => new CleanupSettings(), Set, log, s => s with { Broken = true });

    /// <summary>
    /// With the folders and what is kept by their real paths, since that is how the system names what a process has open. A keep counts by
    /// the name it was given too.
    /// </summary>
    public CleanupSettings OnRealPaths() => this with
    {
        Folders = [.. Folders.Select(f => f with { Path = RealPath(f.Path) }).Distinct()],
        Keep = [.. Keep.SelectMany(k => k.What.StartsWith('/') ? [k, k with { What = Real(k.What) }, .. Longer(k)] : new[] { k }).Distinct()],
    };

    /// <summary>The path with every link in it followed; of one that is not there, in the part that is.</summary>
    public static string RealPath(string path)
    {
        var there = path;
        while (!Path.Exists(there) && Path.GetDirectoryName(there) is { } parent) there = parent;
        return there.Length == path.Length ? RepoPaths.RealPath(path) : Path.Combine(RepoPaths.RealPath(there), path[there.Length..].TrimStart('/'));
    }

    /// <summary>What is there by a longer reading of the line (<see cref="CleanupKeep.MayName"/>), by its real path.</summary>
    private static IEnumerable<CleanupKeep> Longer(CleanupKeep keep)
    {
        var line = $"{keep.What} {keep.Why}";
        for (var end = line.IndexOf(' ', keep.What.Length + 1); end > 0; end = end < line.Length ? line.IndexOf(' ', end + 1) is var next and > 0 ? next : line.Length : -1)
            if (Path.Exists(line[..end])) yield return keep with { What = RealPath(line[..end]) };
    }

    private static string Real(string path)
    {
        var wild = path.IndexOfAny(['*', '?']);
        if (wild < 0) return RealPath(path);
        var sure = path.LastIndexOf('/', wild);
        return sure <= 0 ? path : RealPath(path[..sure]) + path[sure..];
    }

    /// <summary>Why a path stays by the keep list; null when it does not.</summary>
    public string? KeepsPath(string path)
    {
        foreach (var keep in Keep.Where(k => k.What.StartsWith('/')))
            for (var at = path; at is { Length: > 1 }; at = Path.GetDirectoryName(at))
                if (FileSystemName.MatchesSimpleExpression(keep.What, at, ignoreCase: false) || keep.MayName(at)) return $"the keep list: {keep.Why}";
        return null;
    }

    /// <summary>Whether something under a path is on the keep list, or may be: a folder that holds it can't go whole.</summary>
    public bool KeepsInside(string path) => Keep.Any(k =>
    {
        var wild = k.What.IndexOfAny(['*', '?']);
        var sure = wild < 0 ? k.What : k.What[..wild];
        return sure.StartsWith(path + "/", StringComparison.Ordinal) || $"{k.What} {k.Why}".StartsWith(path + "/", StringComparison.Ordinal) || (wild >= 0 && (path + "/").StartsWith(sure, StringComparison.Ordinal) && k.What[wild..].Contains('/', StringComparison.Ordinal));
    });

    internal static CleanupSettings Set(CleanupSettings settings, string name, string? value)
    {
        var words = (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (settings.Keep.Count + settings.Folders.Count >= MaxEntries) throw new FormatException($"at most {MaxEntries} folders can be named");
        return name switch
        {
            "folder" => words switch
            {
                [var path] when IsPath(path) => settings with { Folders = [.. settings.Folders, new(Path.TrimEndingDirectorySeparator(path))] },
                [var path, var only] when IsPath(path) && only.StartsWith("only=", StringComparison.Ordinal) && only.Length > 5 =>
                    settings with { Folders = [.. settings.Folders, new(Path.TrimEndingDirectorySeparator(path), only[5..])] },
                _ => throw new FormatException("folder takes a whole path, not a home folder or the top of the disk, and only=<pattern> for some of the names in it"),
            },
            "keep" when words.Length >= 2 && (words[0].StartsWith('/') || TranscriptTrim.Uuid().Match(words[0]).Value == words[0]) =>
                settings with { Keep = [.. settings.Keep, new(words[0].TrimEnd('/'), value![(value!.IndexOf(words[0], StringComparison.Ordinal) + words[0].Length)..].Trim())] },
            "keep" => throw new FormatException("keep takes a whole path or the id of a Claude thread, and why it stays"),
            "cache" => words.Length == 1 ? settings with { Caches = [.. settings.Caches, words[0]] } : throw new FormatException("cache takes one name"),
            "owner-file" => words.Length == 1 && !words[0].Contains('/', StringComparison.Ordinal) ? settings with { OwnerFiles = [.. settings.OwnerFiles, words[0]] } : throw new FormatException("owner-file takes one file name"),
            "transcripts" => settings with { Transcripts = value switch { "on" => true, "off" => false, _ => throw new FormatException("transcripts is on or off") } },
            "transcript-idle-hours" => settings with { TranscriptIdle = Hours() },
            "original-hours" => settings with { OriginalKept = Hours() },
            "folder-idle-hours" => settings with { FolderIdle = Hours() },
            "cache-idle-hours" => settings with { CacheIdle = Hours() },
            "full-idle-hours" => settings with { FullIdle = Hours() },
            "full-percent" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var percent) && percent is >= 10 and <= 100
                ? settings with { FullPercent = percent } : throw new FormatException("full-percent is a number from 10 to 100"),
            // Elsewhere a name that isn't known changes nothing. Here it may be a misspelt keep.
            _ => throw new FormatException($"{name} is no setting of this file"),
        };

        TimeSpan Hours() => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var hours) && hours is >= LeastHours and <= MostHours
            ? TimeSpan.FromHours(hours) : throw new FormatException($"{name} is a number from {LeastHours} to {MostHours}");

        static bool IsPath(string path)
        {
            return path.StartsWith('/') && Path.GetFullPath(path) == path && IsTemporary(path);
        }
    }

    /// <summary>A home folder, or what it is in, is no temporary folder, and neither is one at the top of the disk but <c>/tmp</c>.</summary>
    public static bool IsTemporary(string path)
    {
        var (whole, home) = (Path.TrimEndingDirectorySeparator(path), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return (whole == "/tmp" || whole.LastIndexOf('/') > 0)
            && !(home + "/").StartsWith(whole + "/", StringComparison.Ordinal) && !(RepoPaths.RealPath(home) + "/").StartsWith(whole + "/", StringComparison.Ordinal);
    }
}
