namespace BeagleTerm.SessionServer;

/// <summary>
/// A window's automatic reply to a question the program asked its terminal, by what it answers: the output frame the question
/// ended in (its <c>seq</c>), its text, and which one of that text to that frame it is. <c>terminal/question-answers.ts</c> names it.
/// </summary>
internal readonly record struct AnswerName(long Seq, string Text, int Index)
{
    internal const int MaxTextLength = 64;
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

    private readonly HashSet<AnswerName> _answered = [];
    private readonly Queue<AnswerName> _order = new();

    /// <summary>Whether this reply goes to the program: true for the first one to its question.</summary>
    public bool Take(AnswerName name)
    {
        if (!_answered.Add(name)) return false;
        _order.Enqueue(name);
        if (_order.Count > Kept) _answered.Remove(_order.Dequeue());
        return true;
    }

    /// <summary>The reply did not reach the program: another window's may.</summary>
    public void GiveBack(AnswerName name) => _answered.Remove(name);
}
