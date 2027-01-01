using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>A branch here or of a remote, by its full name.</summary>
internal sealed record GitRef(string Name, string Tip, DateTime At, string By);

/// <summary>
/// What git says of one repository's references, for everyone who asks and all its worktrees: each question goes to git once, and who asks
/// meanwhile waits for the same answer. It holds until a file behind the references changes (<see cref="Now"/>). What git gave no answer to is asked again.
/// </summary>
internal sealed class RefsReading
{
    private const string Heads = "refs/heads/", Remotes = "refs/remotes/", Origin = Remotes + "origin/";
    /// <summary>More repositories than these are not kept: the one nobody asked about for longest is forgotten.</summary>
    private const int MaxRepositories = 256;

    private sealed class Place
    {
        public readonly Lock Gate = new();
        public RefsReading? Last;
        public long AskedAt;
    }

    private static readonly ConcurrentDictionary<string, Place> Places = new(StringComparer.Ordinal);

    /// <summary>The files it was read with; null: they could not be read, and it is nobody else's.</summary>
    private readonly Dictionary<string, RefFile>? _files;
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _answers = new(StringComparer.Ordinal);

    public RefsReading(Dictionary<string, RefFile>? files = null) => _files = files;

    /// <summary>The reading that holds now.</summary>
    /// <param name="repository">The git folder its worktrees share (<see cref="RepositoryGit.PlaceOf"/>).</param>
    public static RefsReading Now(string repository)
    {
        if (Places.Count >= MaxRepositories && !Places.ContainsKey(repository)) Places.TryRemove(Places.MinBy(p => Volatile.Read(ref p.Value.AskedAt)).Key, out _);
        var place = Places.GetOrAdd(repository, _ => new());
        Volatile.Write(ref place.AskedAt, Stopwatch.GetTimestamp());
        lock (place.Gate)
        {
            // Before git is asked anything: what moves from here on is another state of the files.
            if (RefFile.All(repository, place.Last?._files) is not { } files) return new();
            return place.Last?._files is { } last && RefFile.AreSame(last, files) ? place.Last : place.Last = new(files);
        }
    }

    /// <summary>The branches here and of the remotes; null: git did not say.</summary>
    public async Task<IReadOnlyDictionary<string, GitRef>?> RefsAsync(string folder, CancellationToken ct) => await AskAsync("refs", async () =>
    {
        var r = await RepositoryGit.ReadAsync(folder, ["for-each-ref", "--format=%(refname)%00%(objectname)%00%(committerdate:unix)%00%(authorname)", Heads, Remotes], CancellationToken.None).ConfigureAwait(false);
        return !IsWhole(r) ? null : Lines(r).Select(l => l.Split('\0')).Where(p => p.Length == 4)
            .Select(p => new GitRef(p[0], p[1], Time(p[2]), p[3])).ToDictionary(b => b.Name, StringComparer.Ordinal);
    }, ct).ConfigureAwait(false);

    /// <summary>What <c>origin</c> calls its default; empty: nothing. Null: git did not say.</summary>
    public Task<string?> DefaultAsync(string folder, CancellationToken ct) => AskAsync("default", async () =>
    {
        var r = await RepositoryGit.ReadAsync(folder, ["symbolic-ref", "--quiet", Origin + "HEAD"], CancellationToken.None).ConfigureAwait(false);
        // 1 is git's "none".
        return r is not { TimedOut: false, ExitCode: 0 or 1 } ? null : r.Stdout.Trim() is var target && target.StartsWith(Origin, StringComparison.Ordinal) ? target : "";
    }, ct);

    /// <summary>What git calls the folder the worktrees share; null outside git, and where git can't open it.</summary>
    public Task<string?> RepositoryAsync(string folder, CancellationToken ct) => AskAsync("repository", () => RepositoryGit.CommonAsync(folder, CancellationToken.None), ct);

    /// <summary><see cref="RepositoryGit.WorktreesAsync"/>.</summary>
    public Task<List<GitWorktree>?> WorktreesAsync(string folder, CancellationToken ct) => AskAsync("worktrees", () => RepositoryGit.WorktreesAsync(folder, CancellationToken.None), ct);

    /// <summary>The branches with a commit that <paramref name="commit"/> does not contain, in one question for all of them; null: git did not say.</summary>
    public Task<HashSet<string>?> OutsideAsync(string folder, string commit, CancellationToken ct) => NamesAsync(folder, "--no-merged=" + commit, [Heads, Remotes], ct);

    /// <summary>The local branches that hold a commit; null: git did not say.</summary>
    public Task<HashSet<string>?> HoldersAsync(string folder, string commit, CancellationToken ct) => NamesAsync(folder, "--contains=" + commit, [Heads], ct);

    private Task<HashSet<string>?> NamesAsync(string folder, string which, string[] under, CancellationToken ct) => AskAsync(which, async () =>
    {
        var r = await RepositoryGit.ReadAsync(folder, ["for-each-ref", which, "--format=%(refname)", .. under], CancellationToken.None).ConfigureAwait(false);
        return IsWhole(r) ? Lines(r).ToHashSet(StringComparer.Ordinal) : null;
    }, ct);

    /// <param name="ask">Goes on when whoever asked first has given up: others wait for it, and every git ends by itself.</param>
    private async Task<T?> AskAsync<T>(string question, Func<Task<T?>> ask, CancellationToken ct) where T : class
    {
        var asked = _answers.GetOrAdd(question, _ => new(async () => await ask().ConfigureAwait(false)));
        try { return (T?)await asked.Value.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            if (asked.Value is { IsCompleted: true } done && !(done.IsCompletedSuccessfully && done.Result is not null)) _answers.TryRemove(new(question, asked));
        }
    }

    private static bool IsWhole(ProcessRunner.BoundedResult r) => r is { ExitCode: 0, TimedOut: false, Truncated: false };
    private static IEnumerable<string> Lines(ProcessRunner.BoundedResult r) => r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'));
    private static DateTime Time(string unix) =>
        long.TryParse(unix, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : DateTime.MinValue;
}

/// <summary>One of the files that say where a repository's references and worktrees are.</summary>
/// <param name="IsYoung">It was written so shortly before it was read that it can be written again at what looks like the same time: then its text is read again.</param>
internal sealed record RefFile(DateTime WrittenAt, long Length, string Text, bool IsYoung)
{
    private static readonly TimeSpan Young = TimeSpan.FromSeconds(2);
    private static readonly EnumerationOptions Everywhere = new() { RecurseSubdirectories = true, MaxRecursionDepth = 64, AttributesToSkip = FileAttributes.None, IgnoreInaccessible = false };

    /// <summary>All of them, by path; null when one can't be read, or git would not take the folder for a repository.</summary>
    /// <param name="before">As they were last read: one that was not written since is not read again.</param>
    public static Dictionary<string, RefFile>? All(string repository, Dictionary<string, RefFile>? before)
    {
        var all = new Dictionary<string, RefFile>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(Path.Combine(repository, "HEAD")) || !Directory.Exists(Path.Combine(repository, "objects"))) return null;
            foreach (var name in new[] { "HEAD", "config", "packed-refs", "shallow" }) Add(new(Path.Combine(repository, name)));
            Add(new(Path.Combine(repository, "reftable", "tables.list")));
            foreach (var file in new DirectoryInfo(Path.Combine(repository, "refs")).EnumerateFiles("*", Everywhere)) Add(file);
            if (new DirectoryInfo(Path.Combine(repository, "worktrees")) is { Exists: true } trees)
                foreach (var tree in trees.EnumerateDirectories())
                {
                    Add(new(Path.Combine(tree.FullName, "HEAD")));
                    Add(new(Path.Combine(tree.FullName, "gitdir")));
                    Add(new(Path.Combine(tree.FullName, "reftable", "tables.list")));
                }
        }
        // One was removed or replaced meanwhile, or is not ours to read.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        return all;

        void Add(FileInfo file)
        {
            // What git is just writing, and puts in the place of another.
            if (!file.Exists || file.Name.EndsWith(".lock", StringComparison.Ordinal)) return;
            var (at, length) = (file.LastWriteTimeUtc, file.Length);
            all[file.FullName] = before?.GetValueOrDefault(file.FullName) is { IsYoung: false } known && known.WrittenAt == at && known.Length == length ? known
                : new(at, length, Read(file.FullName), DateTime.UtcNow - at < Young);
        }
    }

    /// <summary>Whether nothing was written between two readings.</summary>
    public static bool AreSame(Dictionary<string, RefFile> one, Dictionary<string, RefFile> other) => one.Count == other.Count
        && one.All(f => other.TryGetValue(f.Key, out var now) && (ReferenceEquals(f.Value, now) || f.Value.WrittenAt == now.WrittenAt && f.Value.Text == now.Text));

    private static string Read(string path)
    {
        using var handle = RegularFileOpen.Open(path, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
        using var reader = new StreamReader(new FileStream(handle, FileAccess.Read, bufferSize: 0), System.Text.Encoding.Latin1);
        return reader.ReadToEnd();
    }
}
