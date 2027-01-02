using System.Globalization;
using BeagleTerm.SessionServer.Branches;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// When work on a branch without a pull request began: its first commit that is not on the default branch, from the
/// repository on this host, as GitHub gives it for the others. Nothing is fetched.
/// <para>
/// An ask is answered from what was read before and never waits for a disk. What is new or old is read behind it, the longest
/// unread first and each working tree once at a time (<see cref="ReadLine{T}"/>); what a read found is kept, whoever asked for it.
/// </para>
/// </summary>
internal sealed class BranchStarts : IAsyncDisposable
{
    /// <summary>A first commit seldom changes, by a rebase or an amend.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    /// <summary>A repository that has not answered by then (a network drive that hangs) says nothing, and is left alone until it does.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(10);
    internal const int MaxReads = 4;
    internal const int MaxKept = 1024;

    /// <param name="Root">A working tree of the repository.</param>
    /// <param name="After">Only commits made later count, epoch ms: when the branch's name was last merged.</param>
    internal readonly record struct Branch(string Root, string Name, string Default, long? After = null);

    /// <param name="At">The first commit, epoch ms; null where it is not known or there is none.</param>
    /// <param name="Known">Git said so: without <paramref name="At"/> the branch has no such commit.</param>
    internal readonly record struct Start(long? At, bool Known)
    {
        /// <summary>It is in line or being read, so a later ask may know more.</summary>
        public bool Coming { get; init; }
        /// <summary>It is coming, and no read of it has ended yet.</summary>
        public bool Unread { get; init; }
    }

    private sealed class Kept
    {
        public Start Last;
        public DateTimeOffset? ReadAt;
        public long Asked;
    }

    internal Func<Branch, CancellationToken, Task<Start>> Read { get; init; } = GitAsync;

    private readonly TimeProvider _time;
    /// <summary>Held while the line's own lock is taken, never the other way round.</summary>
    private readonly Lock _gate = new();
    private readonly Dictionary<Branch, Kept> _kept = [];
    private readonly ReadLine<Branch> _line;
    private long _asks;

    public BranchStarts(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _line = new ReadLine<Branch>(MaxReads, ReadLimit, _time, (branch, _, ct) => ReadAsync(branch, ct), branch => branch.Root);
    }

    /// <summary>What is known of these branches now. Those that are due are read after it.</summary>
    public IReadOnlyDictionary<Branch, Start> Of(IEnumerable<Branch> branches)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            _asks++;
            var asked = new List<(Branch Branch, Kept Kept)>();
            foreach (var branch in branches.Distinct())
            {
                if (!_kept.TryGetValue(branch, out var kept)) _kept[branch] = kept = new Kept();
                kept.Asked = _asks;
                asked.Add((branch, kept));
            }
            // A read dated ahead was made before the clock was set back: how old it is, is not known.
            _line.Ask([.. asked.Where(a => !(a.Kept.ReadAt is { } at && at <= now && now - at < Fresh))
                .OrderBy(a => a.Kept.ReadAt ?? DateTimeOffset.MinValue).Select(a => (a.Branch, false))]);
            Trim();
            return asked.ToDictionary(a => a.Branch, a =>
            {
                var coming = _line.IsComing(a.Branch);
                return a.Kept.Last with { Coming = coming, Unread = coming && a.Kept.ReadAt is null };
            });
        }
    }

    /// <summary>Done when the readers that run now have worked off the line.</summary>
    internal Task Idle => _line.Idle;

    /// <summary>Under the lock. Those not asked about for the longest go first; what this ask is about, and what is still to be read, stays.</summary>
    private void Trim()
    {
        if (_kept.Count <= MaxKept) return;
        foreach (var (branch, _) in _kept.Where(k => k.Value.Asked < _asks && !_line.IsComing(k.Key)).OrderBy(k => k.Value.Asked).Take(_kept.Count - MaxKept).ToList())
            _kept.Remove(branch);
    }

    private async Task ReadAsync(Branch branch, CancellationToken ct)
    {
        var began = _time.GetUtcNow();
        Start found = default;
        try { found = await Read(branch, ct).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"project work: a branch's first commit was not read ({ex.GetType().Name})"); }
        lock (_gate)
        {
            if (!_kept.TryGetValue(branch, out var kept)) return;
            kept.ReadAt = began;
            // A read that failed says nothing against what an earlier one found.
            if (found.Known) kept.Last = found;
        }
    }

    private static async Task<Start> GitAsync(Branch branch, CancellationToken ct)
    {
        if (!Directory.Exists(branch.Root)) return default;
        // Full names: a branch called like an option or a tag is still that branch.
        var refs = new GitRefs();
        if (await TipAsync("refs/remotes/origin/" + branch.Default).ConfigureAwait(false) is not { } shared
            || await TipAsync("refs/heads/" + branch.Name).ConfigureAwait(false) is not { } tip) return default;
        // Asked of the commits and not of the names: it is then asked once, until one of the two branches moves. A merge only brings in what others did.
        var result = await RepositoryGit.AboutCommitsAsync(branch.Root, [shared, tip],
            ["log", "--reverse", "--no-merges", "--no-show-signature", "--format=%at %ct", $"{shared}..{tip}", "--"], ct).ConfigureAwait(false);
        return result is { ExitCode: 0, TimedOut: false, Truncated: false } ? new Start(First(result.Stdout, branch.After), Known: true) : default;

        // Not in the list of all: a broken reference elsewhere keeps git from giving one, and where case does not count, HEAD can name a
        // branch otherwise than the list does. Git still finds the one asked for.
        async Task<string?> TipAsync(string reference) =>
            (await refs.TipAsync(branch.Root, reference, ct).ConfigureAwait(false)).Sha ?? (await RepositoryGit.CommitAsync(branch.Root, reference, ct).ConfigureAwait(false)).Sha;
    }

    /// <summary>
    /// When the first commit was made, or the first one that came to the branch later than <paramref name="after"/>; lines of when
    /// each was made and when it was committed. A rebase commits it anew, and the work is no younger for it; a merge before it is
    /// the earliest it can have begun. Pure.
    /// </summary>
    internal static long? First(string stdout, long? after = null)
    {
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var times = line.Split(' ', StringSplitOptions.TrimEntries);
            if (times.Length != 2 || !Ms(times[0], out var made) || !Ms(times[1], out var committed) || committed <= after) continue;
            var start = Math.Min(made, committed);
            return start < after ? after : start;
        }
        return null;
    }

    private static bool Ms(string seconds, out long ms)
    {
        var read = long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s < long.MaxValue / 1000;
        ms = read ? s * 1000 : 0;
        return read;
    }

    public ValueTask DisposeAsync() => _line.DisposeAsync();
}
