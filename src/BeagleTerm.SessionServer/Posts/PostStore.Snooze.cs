using System.Collections.Generic;
using System.Linq;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// Posts the user put off. It is one more answer in the one rule for what is on their lists (<see cref="Cleared"/>): a snoozed post
/// is off all of them, on every client, and comes back as new when its time is up. The record is the post's own
/// (<see cref="Post.SnoozedUntil"/>), so it outlives a window and a daemon; one whose time passed while no daemon ran is back as soon
/// as one does. Model: <c>tests/Statewalk/models/snoozed-comes-back.kdl</c>.
/// </summary>
internal sealed partial class PostStore
{
    /// <summary>The longest a post is put off for.</summary>
    internal static readonly TimeSpan MaxSnooze = TimeSpan.FromDays(366);

    /// <summary>
    /// The clock is looked at least this often while something is snoozed: a timer does not count the time a computer sleeps, and
    /// the wall clock can be set.
    /// </summary>
    internal static readonly TimeSpan SnoozeCheck = TimeSpan.FromSeconds(30);

    private ITimer? _alarm;
    private bool _alarmOff;

    /// <summary>Whether the user put it off, and nothing has ended that: an answer, a dismissal and "Mark read" do, an update by its sender does not.</summary>
    internal bool Snoozed(Post n) => n.SnoozedUntil is not null && n.ClearedAt is null && Standing(n);

    /// <summary>Whether the user may put it off: it is one their lists show, and not dealt with. One they have only read, or cleared, may be.</summary>
    internal bool Snoozable(Post n) => Standing(n) && (n.Demand != "ambient" || n.Asks);

    private static bool Standing(Post n) => n.InQueue && n.State == Post.Open && n.Resolved is null && n.Pressed is null;

    /// <summary>Until when it is put off; null while it is not.</summary>
    internal DateTime? SnoozedUntil(Post n) => Snoozed(n) ? n.SnoozedUntil : null;

    /// <summary>Whether the question of <paramref name="processId"/> in <paramref name="thread"/> is put off: its terminal then waits for nobody now.</summary>
    internal bool IsPutOff(string processId, string thread) => OpenIn(processId, thread) is { } post && Snoozed(post);

    internal DateTime UtcNow => Now;

    /// <summary>
    /// Puts posts off until <paramref name="until"/>, or takes that back (null): they are listed again at once. Returns the ones that
    /// changed.
    /// </summary>
    public IReadOnlyList<Post> Snooze(IReadOnlyCollection<string> ids, DateTime? until)
    {
        List<Post> changed = [];
        lock (_lock)
        {
            var now = Now;
            for (var i = 0; i < _posts.Count; i++)
            {
                var n = _posts[i];
                if (!ids.Contains(n.Id) || (until is null ? !Snoozed(n) : !Snoozable(n) || SnoozedUntil(n) == until)) continue;
                // Woken by hand it has been seen, and one that reading takes off is listed while it is unread; by its time either comes back as new.
                _posts[i] = n with { SnoozedUntil = until, ClearedAt = null, ReadAt = until is null && !StaysWhenRead(n) ? null : n.ReadAt ?? now };
                changed.Add(_posts[i]);
            }
        }
        foreach (var n in changed) { Persist(n); Changed?.Invoke(n); }
        WakeDue();
        return changed;
    }

    /// <summary>
    /// Brings back every snoozed post whose time is up, unread, and sets the alarm for the next one. Called when the daemon has
    /// settled, when the user snoozes one, and by the alarm. Not before it has settled: until then the daemon before it may still be
    /// recording answers this one has not read (<see cref="Reload"/>), and a post written now would undo one. A daemon that found a
    /// terminal another one still holds is not settled for a while either: it brings nothing back, and looks again.
    /// </summary>
    internal IReadOnlyList<Post> WakeDue()
    {
        List<Post> woken = [];
        var settled = Settled();
        lock (_lock)
        {
            if (_alarmOff) return woken;
            var now = Now;
            DateTime? next = null;
            for (var i = 0; i < _posts.Count; i++)
            {
                if (_posts[i].SnoozedUntil is not { } until || !Snoozed(_posts[i])) continue;
                if (until <= now && settled)
                {
                    _posts[i] = _posts[i] with { SnoozedUntil = null, ReadAt = null };
                    woken.Add(_posts[i]);
                }
                else if (next is null || until < next) next = until;
            }
            var wait = next is not { } at ? Timeout.InfiniteTimeSpan : !settled ? SnoozeCheck : TimeSpan.FromTicks(Math.Clamp((at - now).Ticks, TimeSpan.TicksPerMillisecond, SnoozeCheck.Ticks));
            if (_alarm is not null) _alarm.Change(wait, Timeout.InfiniteTimeSpan);
            else if (next is not null) _alarm = _time.CreateTimer(
                CallbackGuard.ForTimer("snooze alarm", m => ServerLog.Log(m), () => WakeDue()), null, wait, Timeout.InfiniteTimeSpan);
        }
        foreach (var n in woken)
        {
            ServerLog.Log($"post store: {n.Id} was snoozed and is back");
            Persist(n);
            Changed?.Invoke(n);
        }
        return woken;
    }

    /// <summary>This daemon is handing over or ending: what is due is its successor's to bring back.</summary>
    internal void StopAlarm()
    {
        lock (_lock)
        {
            _alarmOff = true;
            _alarm?.Dispose();
            _alarm = null;
        }
    }

    /// <summary>The hand-over did not happen.</summary>
    internal void ResumeAlarm()
    {
        lock (_lock) _alarmOff = false;
        WakeDue();
    }
}
