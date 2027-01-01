using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Jobs;

/// <summary>What a job says at its start about its output (<c>process.spawn {keep, remove}</c>).</summary>
/// <param name="Keep">Files wanted with its result: <c>out/*.html</c>, looked for in its own temporary folder and where it was started.</param>
/// <param name="Remove">Full paths of what it writes outside its own folder and nobody needs after it.</param>
internal sealed record JobDeclaration(IReadOnlyList<string> Keep, IReadOnlyList<string> Remove)
{
    public static readonly JobDeclaration None = new([], []);
    internal const int Most = 32, MaxLength = 512;

    /// <summary>Reads it from the spawn's params; null with the <paramref name="problem"/> when it can't be done as it says.</summary>
    /// <param name="runsAgain">What the run before it made may still be there: that goes first (<see cref="JobKeeper.Open"/> looks again).</param>
    public static JobDeclaration? Read(JsonElement? spawn, string cwd, string temporary, out string? problem, bool runsAgain = false)
    {
        problem = null;
        if (Texts(spawn, "keep") is not { } keep || Texts(spawn, "remove") is not { } remove)
        {
            problem = $"keep and remove are lists of at most {Most} paths of up to {MaxLength} characters";
            return null;
        }
        foreach (var pattern in keep)
            if (!IsPattern(pattern))
            {
                problem = $"keep: '{pattern}' is not a path below the folder the command starts in, with * and ? in its last part only";
                return null;
            }
        var paths = new List<string>();
        foreach (var named in remove)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(named, cwd));
            problem = named.Split('/', '\\').Contains("..") || !MayRemove(path, cwd, temporary)
                ? $"remove: '{named}' is not below the folder the command starts in or the temporary folder, or a link leads to it"
                : !runsAgain && Path.Exists(path) ? ThereAlready(named) : null;
            if (problem is not null) return null;
            paths.Add(path);
        }
        return new JobDeclaration(keep, paths);
    }

    internal static string ThereAlready(string path) => $"remove: '{path}' is there already, so it is not this command's to remove";

    /// <summary>Whether one of the paths is, holds or is in one that the other removes too.</summary>
    internal bool Overlaps(JobDeclaration other) => Remove.Any(a => other.Remove.Any(b => Holds(a, b) || Holds(b, a)));

    private static List<string>? Texts(JsonElement? spawn, string name)
    {
        if (spawn is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty(name, out var list) || list.ValueKind == JsonValueKind.Null) return [];
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > Most) return null;
        var texts = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= MaxLength } text || text.Any(char.IsControl)) return null;
            texts.Add(text);
        }
        return texts;
    }

    private static bool IsPattern(string pattern)
    {
        var parts = pattern.Split('/', '\\');
        return !Path.IsPathRooted(pattern) && !pattern.Contains(':') && parts.All(p => p.Length > 0 && p is not ("." or ".."))
            && !parts[..^1].Any(p => p.AsSpan().ContainsAny('*', '?'));
    }

    /// <summary>
    /// Whether a path may be removed for a job: it is below where the job started or below the temporary folder, holds neither of them, and
    /// no link is on the way to it. Asked at the start, and again right before it is removed.
    /// </summary>
    internal static bool MayRemove(string path, string cwd, string temporary)
    {
        if (Holds(path, cwd) || Holds(path, temporary)) return false;
        foreach (var root in new[] { cwd, temporary })
        {
            if (!Holds(root, path)) continue;
            var (at, linked) = (Path.GetDirectoryName(path), false);
            for (; at is not null && !Same(at, root); at = Path.GetDirectoryName(at))
                linked |= new DirectoryInfo(at) is { Exists: true, LinkTarget: not null };
            if (!linked) return true;
        }
        return false;
    }

    private static bool Holds(string folder, string path) =>
        Same(folder, path) || path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, Comparison);

    private static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), Comparison);

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
