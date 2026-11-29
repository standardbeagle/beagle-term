using System.Collections.Immutable;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Joins a kitty notification (<c>OSC 99</c>) sent in pieces. A program may send the title and the body
/// as separate sequences, and split either across several, each with <c>d=0</c> until the last; the
/// pieces share an <c>i=</c> id. Delivered piece by piece, the body replaced the title.
///
/// <para>
/// Everything here is bounded, because the pieces are untrusted output: at most
/// <see cref="MaxPendingIds"/> notifications in flight (a new id past it evicts the oldest), each part
/// holding at most <see cref="MaxPartChars"/> raw characters (the rest is dropped; the result is cleaned
/// and cut again on delivery), and a pending notification older than <see cref="MaxAge"/> is discarded
/// rather than kept for a last piece that may never come. One per terminal; not thread-safe — the owner
/// calls it under its own lock.
/// </para>
/// </summary>
internal sealed class Osc99Assembler
{
    internal const int MaxPendingIds = 8;
    /// <summary>Raw characters kept per part before cleaning: generous against stripped controls, still small.</summary>
    internal const int MaxPartChars = 4 * OscSignals.MaxTextChars;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private sealed class Pending
    {
        public readonly StringBuilder Title = new();
        public readonly StringBuilder Body = new();
        public DateTime Started;
    }

    // Insertion order is the eviction order; at most MaxPendingIds entries, so a list is the right size.
    private readonly List<(string Id, Pending Notification)> _pending = [];

    internal int PendingCount => _pending.Count;

    /// <summary>
    /// Takes one piece. Returns the finished notification when this piece completes one (cleaned and
    /// cut like every other notification), or null while more is expected or when it says nothing.
    /// </summary>
    public OscSignals.Notify? Feed(OscSignals.NotifyPart part, DateTime now)
    {
        _pending.RemoveAll(p => now - p.Notification.Started > MaxAge);

        var index = _pending.FindIndex(p => p.Id == part.Id);
        Pending? pending = index >= 0 ? _pending[index].Notification : null;

        if (part.Done && pending is null)
            return Finish(part.Part == "title" ? part.Text : "", part.Part == "body" ? part.Text : "");

        if (pending is null)
        {
            if (_pending.Count >= MaxPendingIds) _pending.RemoveAt(0);
            pending = new Pending { Started = now };
            _pending.Add((part.Id, pending));
        }
        AppendBounded(part.Part == "title" ? pending.Title : pending.Body, part.Text);
        if (!part.Done) return null;

        _pending.RemoveAll(p => ReferenceEquals(p.Notification, pending));
        return Finish(pending.Title.ToString(), pending.Body.ToString());
    }

    /// <summary>Forgets everything in flight (the terminal was reset).</summary>
    public void Clear() => _pending.Clear();

    private static void AppendBounded(StringBuilder sb, string text)
    {
        var room = MaxPartChars - sb.Length;
        if (room <= 0) return;
        sb.Append(text.Length <= room ? text : text[..room]);
    }

    private static OscSignals.Notify? Finish(string title, string body)
    {
        var t = OscSignals.Clean(title, OscSignals.MaxTitleChars);
        var b = OscSignals.Clean(body, OscSignals.MaxTextChars);
        return t.Length == 0 && b.Length == 0 ? null : new OscSignals.Notify(t, b);
    }
}

/// <summary>
/// A terminal's user variables (<c>OSC 1337;SetUserVar</c>), as last set by the program. The daemon
/// keeps them because it outlives the window: a reload, or another window, sees what the shell
/// integration said without the program saying it again.
///
/// <para>
/// Bounded: at most <see cref="MaxVars"/> names, and a NEW name past the cap is refused rather than
/// evicting an older one, so a program spraying names cannot push out what the shell integration set.
/// Names and values arrive already checked and sanitized (<see cref="OscSignals.UserVar"/>). The
/// snapshot is immutable and replaced only on a change, so an unchanged map compares equal by
/// reference — which is what lets the activity publisher notice a change without comparing contents.
/// Not thread-safe — the owner calls it under its own lock.
/// </para>
/// </summary>
internal sealed class UserVarMap
{
    internal const int MaxVars = 32;

    private ImmutableSortedDictionary<string, string> _vars = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary>Null when the program set none; otherwise a snapshot that never changes.</summary>
    public IReadOnlyDictionary<string, string>? Snapshot => _vars.IsEmpty ? null : _vars;

    /// <summary>Applies a set (or, for an empty value, an unset). True if anything changed.</summary>
    public bool Apply(OscSignals.UserVar v)
    {
        if (v.Value.Length == 0)
        {
            if (!_vars.ContainsKey(v.Name)) return false;
            _vars = _vars.Remove(v.Name);
            return true;
        }
        if (_vars.TryGetValue(v.Name, out var current))
        {
            if (current == v.Value) return false;
        }
        else if (_vars.Count >= MaxVars)
        {
            return false;
        }
        _vars = _vars.SetItem(v.Name, v.Value);
        return true;
    }

    public void Clear() => _vars = _vars.Clear();
}
