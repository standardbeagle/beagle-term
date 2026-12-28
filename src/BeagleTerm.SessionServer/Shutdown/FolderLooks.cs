using System.Collections.Concurrent;
using System.Diagnostics;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// Looks at folders that may be on a share that does not answer, where one look can hang for minutes and can't be called off.
/// <para>
/// Each look has a thread of its own: queued to the pool, it waited out its time behind the work of a server that has just
/// started, and a shell whose folder was there did not open again. There is one look per folder at a time, however often it is
/// asked about, and never more than <paramref name="most"/> together: a folder that finds no room within <paramref name="wait"/>
/// is unreachable for now, and is looked at when it is asked about again.
/// </para>
/// </summary>
/// <param name="wait">What a look has, from its own start: who asks about one that hangs already is answered at once.</param>
internal sealed class FolderLooks(int most, TimeSpan wait)
{
    private sealed class UnderWay(Task<string> answer)
    {
        internal Task<string> Answer { get; } = answer;
        internal long Since { get; } = Stopwatch.GetTimestamp();
    }

    private readonly ConcurrentDictionary<string, UnderWay> _underWay = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _room = new(most, most);

    /// <summary>What <paramref name="look"/> says of each folder, or <c>unreachable</c>; after twice the wait at the latest.</summary>
    internal Dictionary<string, string> At(IEnumerable<string> folders, Func<string, string> look)
    {
        var asked = Stopwatch.GetTimestamp();
        var looks = folders.Distinct(StringComparer.Ordinal).ToDictionary(f => f, f => Begin(f, look, asked), StringComparer.Ordinal);
        return looks.ToDictionary(l => l.Key,
            l => l.Value is { } u && u.Answer.Wait(Left(u.Since)) ? u.Answer.Result : "unreachable", StringComparer.Ordinal);
    }

    private UnderWay? Begin(string folder, Func<string, string> look, long asked)
    {
        if (_underWay.TryGetValue(folder, out var there)) return there;
        if (!_room.Wait(Left(asked))) return _underWay.GetValueOrDefault(folder);
        var task = new Task<string>(() =>
        {
            try { return look(folder); }
            finally
            {
                _underWay.TryRemove(folder, out _);
                _room.Release();
            }
        }, TaskCreationOptions.LongRunning);
        var mine = new UnderWay(task);
        var first = _underWay.GetOrAdd(folder, mine);
        if (ReferenceEquals(first, mine)) task.Start(TaskScheduler.Default);
        else _room.Release();
        return first;
    }

    private TimeSpan Left(long since) =>
        wait - Stopwatch.GetElapsedTime(since) is { Ticks: > 0 } left ? left : TimeSpan.Zero;
}
