using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>What git said about commits, which it would say again (<see cref="RepositoryGit.AboutCommitsAsync"/>). Full, it forgets everything: that costs each question one more time.</summary>
internal sealed class KeptAnswers(int maxChars = KeptAnswers.MaxChars)
{
    internal const int MaxChars = 16 << 20;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ProcessRunner.BoundedResult> _answers = new(StringComparer.Ordinal);
    private long _chars;

    public ProcessRunner.BoundedResult? Get(string question)
    {
        lock (_lock) return _answers.TryGetValue(question, out var answer) ? answer : null;
    }

    public void Keep(string question, ProcessRunner.BoundedResult answer)
    {
        var size = question.Length + answer.Stdout.Length;
        // One long answer must not push out all the others.
        if (size > maxChars / 16) return;
        lock (_lock)
        {
            if (_chars + size > maxChars)
            {
                _answers.Clear();
                _chars = 0;
            }
            if (_answers.TryAdd(question, answer)) _chars += size;
        }
    }
}
