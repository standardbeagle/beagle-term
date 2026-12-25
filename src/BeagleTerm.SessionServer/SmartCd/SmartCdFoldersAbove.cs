using System.IO.Enumeration;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>
/// The folders a plain word names beside the way up (docs/features/smart-cd.md): from <c>~/work/core/dev-setup</c>,
/// <c>personal</c> is <c>~/work/personal</c>, because <c>~/work</c> is above here and holds it. Each directory above the
/// current one is looked at, nearest first, for a child of that name; nothing below those children is read.
///
/// <para>
/// The exact name counts first, at every level; only when no level has it does the name ignoring case count, and then
/// only when a single folder has it. A hidden folder is found only by its exact name. The current directory itself is
/// never an answer.
/// </para>
///
/// <para>
/// This reads the user's disks on the way of a <c>cd</c>, so it is bounded: <see cref="MaxLevels"/> levels,
/// <see cref="MaxEntries"/> entries of one directory, and <see cref="Limit"/> in all, after which the answer is "none"
/// and the lookup goes on without it. A read a dead network mount holds cannot be stopped, so it runs on a thread of
/// its own, and at most <see cref="MaxInFlight"/> <c>cd</c>s and as many Tabs are ever waiting for one: counted apart, so
/// Tab on a dead mount never costs a <c>cd</c> its answer.
/// </para>
/// </summary>
internal sealed class SmartCdFoldersAbove
{
    internal const int MaxLevels = 32;
    internal const int MaxEntries = 5_000;
    internal const int MaxInFlight = 4;
    internal static readonly TimeSpan DefaultLimit = TimeSpan.FromMilliseconds(500);

    private const int MaxNameChars = 255;

    private readonly Func<string, bool> _directoryExists;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _finds = new(MaxInFlight, MaxInFlight);
    private readonly SemaphoreSlim _tabs = new(MaxInFlight, MaxInFlight);

    public SmartCdFoldersAbove(Func<string, bool>? directoryExists = null, TimeProvider? time = null)
    {
        _directoryExists = directoryExists ?? Directory.Exists;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How long one lookup may take in all.</summary>
    internal TimeSpan Limit { get; init; } = DefaultLimit;

    /// <summary>Tab's places (a test takes them, as reads a dead mount holds would).</summary>
    internal SemaphoreSlim TabPlaces => _tabs;

    /// <summary>How many directories above are looked at (a test stops at its own tree).</summary>
    internal int Levels { get; init; } = MaxLevels;

    /// <summary>
    /// The folders above <paramref name="cwd"/> that the words name, nearest first: the one a <c>cd</c> goes to, or with
    /// <paramref name="all"/> (a picker) every one. Empty for anything but one plain word.
    /// </summary>
    internal Task<IReadOnlyList<string>> FindAsync(IReadOnlyList<string> words, string? cwd, bool all, CancellationToken ct) =>
        words.Count == 1 && IsPlainName(words[0]) && FrecencyStore.Normalize(cwd) is { } here
            ? BoundedAsync(_finds, () => Find(words[0], here, all), ct)
            : Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>The folders above <paramref name="cwd"/> whose name starts with <paramref name="prefix"/> (ignoring case),
    /// nearest first, for Tab. Hidden ones are left out.</summary>
    internal Task<IReadOnlyList<string>> StartingWithAsync(string prefix, string? cwd, int max, CancellationToken ct) =>
        IsPlainName(prefix) && FrecencyStore.Normalize(cwd) is { } here
            ? BoundedAsync(_tabs, () => StartingWith(prefix, here, max), ct)
            : Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>One name of a folder: no path, option, home or drive, and nothing the system reads as another name.</summary>
    internal static bool IsPlainName(string word) =>
        word.Length is > 0 and <= MaxNameChars
        && word[0] is not ('-' or '~')
        && word.IndexOfAny(['/', '\\', ':', '*', '?']) < 0
        && !word.Any(char.IsControl)
        && word.Any(c => c != '.')
        // Windows drops a trailing dot or space, so the folder it opens has another name.
        && !(OperatingSystem.IsWindows() && word[^1] is '.' or ' ');

    /// <summary>Whether <paramref name="path"/> is a folder directly below the root of its file system or drive.</summary>
    internal static bool IsBelowRoot(string path) =>
        Path.GetDirectoryName(path) is { } parent && Path.GetPathRoot(path) == parent;

    private IReadOnlyList<string> Find(string word, string here, bool all)
    {
        var found = new List<string>();
        foreach (var parent in Above(here))
        {
            var path = Path.Combine(parent, word);
            if (IsHere(path, here) || !_directoryExists(path)) continue;
            found.Add(path);
            if (!all) return found;
        }
        // A file system that ignores case has answered already.
        if (found.Count > 0 || FrecencyStore.PathComparer.Equals("a", "A")) return found;

        foreach (var parent in Above(here))
        {
            var (names, complete) = Children(parent, name => name.Equals(word, StringComparison.OrdinalIgnoreCase));
            // Another folder of the name may be among the entries not read: nothing says this one is the only one.
            if (!complete && !all) return [];
            found.AddRange(names.Select(n => Path.Combine(parent, n)).Where(p => !IsHere(p, here)));
            if (!all && found.Count > 1) return [];
        }
        return found;
    }

    private IReadOnlyList<string> StartingWith(string prefix, string here, int max)
    {
        var found = new List<string>();
        foreach (var parent in Above(here))
        {
            var (names, _) = Children(parent, name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            names.Sort(StringComparer.OrdinalIgnoreCase);
            found.AddRange(names.Select(n => Path.Combine(parent, n)).Where(p => !IsHere(p, here)));
            if (found.Count >= max) return found.GetRange(0, max);
        }
        return found;
    }

    private static bool IsHere(string path, string here) => FrecencyStore.PathComparer.Equals(path, here);

    private IEnumerable<string> Above(string here)
    {
        var level = 0;
        for (var dir = Path.GetDirectoryName(here); dir is not null && level < Levels; dir = Path.GetDirectoryName(dir), level++)
            yield return dir;
    }

    /// <summary>The folders of <paramref name="parent"/> whose name <paramref name="wanted"/> takes, hidden ones left out;
    /// whether every entry was read. A directory that cannot be read at all has none to show.</summary>
    private static (List<string> Names, bool Complete) Children(string parent, Func<string, bool> wanted)
    {
        var names = new List<string>();
        var read = 0;
        try
        {
            // Every entry comes back (null for one not wanted) so that the count is of what was read. Only a wanted
            // name is asked whether it is a directory: for a link that is a look at its target, on another disk perhaps.
            var entries = new FileSystemEnumerable<string?>(parent,
                (ref FileSystemEntry e) =>
                {
                    var name = e.FileName.ToString();
                    return name[0] != '.' && wanted(name) && e.IsDirectory && !e.IsHidden ? name : null;
                },
                new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 });
            foreach (var name in entries)
            {
                if (++read > MaxEntries) return (names, false);
                if (name is not null) names.Add(name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (names, read == 0); // broke off partway: there may be more
        }
        return (names, true);
    }

    private async Task<IReadOnlyList<string>> BoundedAsync(SemaphoreSlim places, Func<IReadOnlyList<string>> look,
        CancellationToken ct)
    {
        if (!places.Wait(0, CancellationToken.None)) return []; // every place waits for a disk that does not answer
        var looking = Task.Factory.StartNew(() =>
        {
            try { return look(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return []; }
            finally { places.Release(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try { return await looking.WaitAsync(Limit, _time, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            ServerLog.Log($"smart cd: the folders above did not answer in {Limit.TotalMilliseconds:0}ms; left out");
            return [];
        }
    }
}
