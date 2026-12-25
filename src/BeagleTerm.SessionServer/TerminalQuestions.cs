using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Who answers what a program asks its terminal: where is the cursor, are you there, what are you. A window that shows the terminal
/// does, by itself. With none there the question went unanswered for good, as a window that attaches later is given the screen, and
/// a screen holds no question. PowerShell 7.7 then waited ten seconds and showed characters at its prompt that nobody typed.
///
/// <para>
/// The daemon's own screen reads the same bytes and has its answer at the point of the question. It is written when no window is
/// there to receive the question, and when the window that received it goes, attaches anew or is painted over before it replied.
/// From then on the question is settled: a window's reply to it, named by its frame (<see cref="AnswerName"/>), is dropped.
/// Every order of question, reply and window is in the model unheard-question.
/// </para>
/// <para>
/// Only what the daemon knows is answered. The terminal's colours are the window's theme, and what the emulator says about its
/// keyboard and its size on screen is not what a window says: those questions wait for a window, as before.
/// </para>
/// Not thread-safe: <see cref="PtyOutputPump"/> asks under its lock.
/// </summary>
internal sealed class TerminalQuestions(TimeProvider clock)
{
    /// <summary>Longer ago than this, a program has stopped waiting, and an answer would be typed into whatever reads next.</summary>
    internal static readonly TimeSpan StillWaits = TimeSpan.FromSeconds(2);

    /// <summary>Questions a window has not replied to that are remembered; a program that asks more without reading is on its own.</summary>
    internal const int Kept = 64;

    private readonly record struct Open(long Seq, string Answer, long AskedAt);

    private readonly List<Open> _open = [];

    /// <summary>Every question up to this chunk is settled. -1: none yet.</summary>
    public long SettledThrough { get; private set; } = -1;

    public bool AnyOpen => _open.Count > 0;

    /// <summary>The screen has <paramref name="answer"/> to a question that ended in chunk <paramref name="seq"/>.</summary>
    public void Asked(long seq, string answer)
    {
        if (KindOf(answer) == Kind.None) return;
        if (_open.Count == Kept) _open.RemoveAt(0);
        _open.Add(new Open(seq, answer, clock.GetTimestamp()));
    }

    /// <summary>
    /// No window will reply to what was asked up to chunk <paramref name="seq"/>: the daemon's answers, in the order of the questions.
    /// </summary>
    public List<string> Settle(long seq)
    {
        List<string> answers = [];
        var count = 0;
        for (; count < _open.Count && _open[count].Seq <= seq; count++)
            if (clock.GetElapsedTime(_open[count].AskedAt) < StillWaits) answers.Add(_open[count].Answer);
        _open.RemoveRange(0, count);
        if (seq > SettledThrough) SettledThrough = seq;
        return answers;
    }

    /// <summary>A window replies to a question in the frame that ended with chunk <paramref name="seq"/>. False: it is settled already.</summary>
    public bool Replied(long seq, string reply)
    {
        var kind = KindOf(reply);
        if (kind == Kind.None) return true;
        if (seq <= SettledThrough) return false;
        Close(kind, seq);
        return true;
    }

    /// <summary>Input that names no question. What looks like a reply is one, from a client that does not name them, and is never held back.</summary>
    public void Typed(string input)
    {
        if (KindOf(input) is var kind and not Kind.None) Close(kind, long.MaxValue);
    }

    /// <summary>By kind, not by text: a window need not agree with the daemon on what it is, and may have another width.</summary>
    private void Close(Kind kind, long seq)
    {
        var i = _open.FindIndex(q => q.Seq <= seq && KindOf(q.Answer) == kind);
        if (i >= 0) _open.RemoveAt(i);
    }

    private enum Kind { None, Cursor, ExtendedCursor, Status, Device, DeviceVersion }

    /// <summary>What a reply of only digits and semicolons between its marks answers; None for anything else.</summary>
    private static Kind KindOf(string reply)
    {
        if (reply.Length is < 4 or > AnswerName.MaxTextLength || !reply.StartsWith("\x1b[", StringComparison.Ordinal)) return Kind.None;
        var mark = reply[2] is '?' or '>' ? reply[2] : '\0';
        var numbers = reply.AsSpan(mark == '\0' ? 2 : 3)[..^1];
        if (numbers.IsEmpty || numbers.IndexOfAnyExcept("0123456789;") >= 0) return Kind.None;
        return (mark, reply[^1]) switch
        {
            ('\0', 'R') when numbers.Contains(';') => Kind.Cursor,
            ('?', 'R') when numbers.Contains(';') => Kind.ExtendedCursor,
            ('\0', 'n') when numbers is "0" => Kind.Status,
            ('?', 'c') => Kind.Device,
            ('>', 'c') => Kind.DeviceVersion,
            _ => Kind.None,
        };
    }
}

/// <summary>
/// Writes the daemon's answers to a program, in order and one at a time, away from the read loop: a program that does not read its
/// input must not hold up its own output. One that leaves <see cref="MaxWaiting"/> unread gets no more.
/// </summary>
internal sealed class TerminalAnswerWriter(string label, Action<byte[]> write)
{
    internal const int MaxWaiting = 64;

    private readonly Queue<string> _waiting = new(); // guards itself, _underWay and _writing
    private int _underWay;
    private bool _writing;

    /// <summary>Answers handed over and not written yet. For tests and the state driver.</summary>
    internal int UnderWay => Volatile.Read(ref _underWay);

    public void Write(string answer)
    {
        lock (_waiting)
        {
            if (_underWay == MaxWaiting) return;
            _underWay++;
            _waiting.Enqueue(answer);
            if (_writing) return;
            _writing = true;
        }
        ThreadPool.UnsafeQueueUserWorkItem(static me => CallbackGuard.Run("terminal answers", m => ServerLog.Log(m), me.WriteAll), this, preferLocal: false);
    }

    /// <summary>One thread writes, however many answers wait: a program that does not read its input holds up no more than that.</summary>
    private void WriteAll()
    {
        while (true)
        {
            string? answer;
            lock (_waiting)
                if (!_waiting.TryDequeue(out answer))
                {
                    _writing = false;
                    return;
                }
            try { write(Encoding.ASCII.GetBytes(answer)); }
            catch (Exception ex) { ServerLog.Log($"{label}: an answer to its program was not written: {ex.GetType().Name}"); }
            finally { lock (_waiting) _underWay--; }
        }
    }
}
