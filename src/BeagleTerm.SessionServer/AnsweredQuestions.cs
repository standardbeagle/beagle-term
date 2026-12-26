namespace BeagleTerm.SessionServer;

/// <summary>
/// A window's automatic reply to a question the program asked its terminal, by what it answers: the output frame the question
/// ended in (its <c>seq</c>), what it answers there, and which one of those in that frame it is. <c>terminal/question-answers.ts</c> names it.
/// </summary>
/// <param name="Text">The reply as the window wrote it.</param>
/// <param name="Asks">
/// What was asked, where windows can answer that differently: where the cursor is depends on a window's width, a colour on its theme.
/// Null when the text says it, and from a window that does not tell.
/// </param>
/// <param name="Cols">The width of the terminal that replied; 0 when the window does not say.</param>
/// <param name="Rows">Its height, likewise.</param>
internal readonly record struct AnswerName(long Seq, string Text, int Index, string? Asks = null, int Cols = 0, int Rows = 0)
{
    internal const int MaxTextLength = 64;

    /// <summary>The question alone: every window's reply to it has the same.</summary>
    internal (long Seq, string Asks, int Index) Question => (Seq, Asks ?? Text, Index);
}

/// <summary>
/// The questions of one program that have their answer. Every window that shows a terminal answers for it, and the program reads
/// one reply: the others would stand in front of the next command as typed text. The first reply to a question goes through.
/// Only what a window names is held back, so a key that looks like a reply never is.
///
/// <para>
/// Which are answered is kept one by one, not up to a mark: a window that opened a moment ago can answer the second question
/// before the only window that saw the first has answered that one. In doubt a reply passes: of more than <see cref="Kept"/>
/// the oldest is forgotten, and a second reply to it would be typed, where a mark would lose a question its only one.
/// </para>
/// Not thread-safe: <see cref="ManagedProcess"/> asks under a lock.
/// </summary>
internal sealed class AnsweredQuestions
{
    internal const int Kept = 1024;

    private readonly HashSet<(long, string, int)> _answered = [];
    private readonly Queue<(long, string, int)> _order = new();

    /// <summary>Whether this reply goes to the program: true for the first one to its question.</summary>
    public bool Take(AnswerName name)
    {
        if (!_answered.Add(name.Question)) return false;
        _order.Enqueue(name.Question);
        if (_order.Count > Kept) _answered.Remove(_order.Dequeue());
        return true;
    }

    /// <summary>The reply did not reach the program: another window's may.</summary>
    public void GiveBack(AnswerName name) => _answered.Remove(name.Question);
}
