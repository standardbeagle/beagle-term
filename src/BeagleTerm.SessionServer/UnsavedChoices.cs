using System.Diagnostics;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The user's choices that are not on disk yet, over all of this daemon's <see cref="ChoiceFile"/>s. Windows can refuse a write for as
/// long as another program holds the file, and a disk can stay full: the choice applies, but the next restart would lose it. So the files
/// that are behind are written again in the background until that works, and the user is told while it does not (<see cref="Tell"/>).
///
/// <para>Nothing waits for it: a request tries once (<see cref="SharedFile"/>), all later tries are made on a timer.</para>
/// <para>
/// The next daemon of a live upgrade reads these files and writes them from then on. A late try of this one would put old choices over
/// newer ones, so none is made once the files are handed over. Model: tests/Statewalk/models/checked/choices-saved-later.kdl.
/// </para>
/// </summary>
internal sealed class UnsavedChoices(TimeProvider? time = null) : IHandoverParticipant, IDisposable
{
    /// <summary>A choice is worth waiting for, but not for days: a file that can never be written must not keep an old daemon on.</summary>
    internal static readonly TimeSpan HoldsUpgradeFor = TimeSpan.FromMinutes(10);
    /// <summary>The terminals are paused meanwhile.</summary>
    internal static readonly TimeSpan HandoverTimeout = TimeSpan.FromSeconds(0.75);
    internal const string NotSavedWords = "a choice you made could not be saved";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly List<ChoiceFile> _files = [];
    private ITimer? _retry;
    private int _retries;
    private long? _behindSince;
    private bool _disposed;
    private volatile bool _held;

    private readonly object _tellLock = new();
    private bool _told;

    /// <summary>
    /// Says what is not saved, or with an empty list that everything is; and whether it is tried again. Called at each failed try, so it
    /// must not repeat itself.
    /// </summary>
    public Action<IReadOnlyList<ChoiceFile>, bool>? Tell { get; set; }

    /// <summary>Whether another daemon has taken this one's place, and with it the files.</summary>
    public Func<bool> FilesAreAnothers { get; set; } = static () => false;

    internal bool IsHeld => _held || FilesAreAnothers();

    internal void Add(ChoiceFile file)
    {
        lock (_lock) _files.Add(file);
    }

    private List<ChoiceFile> Behind()
    {
        lock (_lock) return [.. _files.Where(f => f.Problem is not null)];
    }

    /// <summary>A file was written at the user's request, or could not be. The first failure is not told: a scanner holds a file for a moment.</summary>
    internal void Wrote(bool saved)
    {
        // With another daemon in this one's place there is no later try to wait for.
        if (saved || FilesAreAnothers()) Report(triedAgain: !saved);
        else StillBehind();
    }

    private void StillBehind(TimeSpan? wait = null)
    {
        lock (_lock)
        {
            _behindSince ??= _time.GetTimestamp();
            Arm(wait);
        }
    }

    /// <summary>In 2 seconds, then in twice that each time, up to a minute. Called under the lock.</summary>
    private void Arm(TimeSpan? wait)
    {
        if (_retry is not null || _disposed || IsHeld) return;
        _retry = _time.CreateTimer(CallbackGuard.ForTimer("choices not saved yet", m => ServerLog.Log(m), TryAgain), null,
            wait ?? TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(_retries, 5))), Timeout.InfiniteTimeSpan);
    }

    private void TryAgain()
    {
        lock (_lock)
        {
            _retry?.Dispose();
            _retry = null;
            if (_disposed || IsHeld) return; // ResumeWrites tries again
            _retries++;
        }
        WriteBehind();
        Report(triedAgain: true);
        if (Behind().Count > 0) StillBehind();
    }

    private void WriteBehind()
    {
        foreach (var file in Behind()) file.Write();
    }

    /// <summary>One at a time, and each reads the files itself: the last one to speak says how it is.</summary>
    private void Report(bool triedAgain)
    {
        lock (_tellLock)
        {
            var behind = Behind();
            if (behind.Count == 0)
                lock (_lock) (_behindSince, _retries) = (null, 0);
            // While the files are handed over only that all is saved is said: the next daemon would take the notice for a loss.
            if (behind.Count == 0 ? !_told : _held || !(triedAgain || _told)) return;
            _told = behind.Count > 0;
            Tell?.Invoke(behind, !FilesAreAnothers());
        }
    }

    /// <summary>This daemon stops: what is behind is tried once more. No time at all when everything is saved.</summary>
    public void SaveBeforeStop(TimeSpan within) => TryWithin(within);

    private void TryWithin(TimeSpan within)
    {
        if (IsHeld || Behind().Count == 0) return;
        Task.Run(() =>
        {
            WriteBehind();
            Report(triedAgain: true);
        }).Wait(within);
    }

    string? IHandoverParticipant.NotSaved(TimeSpan tryFor) => NotSaved(tryFor);
    internal string? NotSaved(TimeSpan tryFor)
    {
        if (tryFor > TimeSpan.Zero) TryWithin(tryFor);
        if (Behind() is not [var first, ..]) return null;
        lock (_lock)
            if (_behindSince is { } since && _time.GetElapsedTime(since) >= HoldsUpgradeFor) return null;
        return $"{NotSavedWords}: {first.Problem}";
    }

    string? IHandoverParticipant.HoldWrites() => HoldWrites(HandoverTimeout);

    /// <summary>
    /// From here on nothing here writes the files. A choice that is still behind goes with this daemon, and the next one says so
    /// (<see cref="Posts.HostNotices.ChoicesMayBeLost"/>); a write that does not end could land on the next daemon's, so it ends the upgrade.
    /// </summary>
    internal string? HoldWrites(TimeSpan within)
    {
        _held = true;
        ChoiceFile[] files;
        lock (_lock) files = [.. _files];
        var clock = Stopwatch.StartNew();
        foreach (var file in files)
            if (!file.IsIdleWithin(within > clock.Elapsed ? within - clock.Elapsed : TimeSpan.Zero)) return "a choice you made is still being saved";
        return null;
    }

    public void ResumeWrites()
    {
        _held = false;
        if (Behind().Count == 0) return;
        lock (_lock)
        {
            _retry?.Dispose();
            _retry = null;
        }
        StillBehind(TimeSpan.Zero);
    }

    void IHandoverParticipant.OnProcessesAdopted(IEnumerable<string> processIds) { }
    void IHandoverParticipant.OnProcessesHandedOver(IEnumerable<string> processIds) { }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _retry?.Dispose();
            _retry = null;
        }
    }
}
