namespace BeagleTerm.Agents.Turns;

/// <summary>
/// What one tool call brought, to be read under its row: what it printed, what it changed, or the plan it handed over.
/// Bounded here, once, for every window. Null is "nothing of this kind in this news", so a later one adds to an earlier.
/// </summary>
/// <param name="Omitted">Characters left out of the middle of <paramref name="Output"/>.</param>
public sealed record ChatCallResult(
    string Id, string? Output = null, long Omitted = 0, IReadOnlyList<ChatFileChange>? Changes = null, ChatPlan? Plan = null)
{
    public Dictionary<string, object?> ToWire(string sessionId)
    {
        var wire = new Dictionary<string, object?> { ["sessionId"] = sessionId, ["id"] = Id };
        if (Output is not null) { wire["output"] = Output; wire["omitted"] = Omitted; }
        if (Changes is not null)
            wire["changes"] = Changes.Select(c => new { path = c.Path, before = c.Before, after = c.After, cut = c.Cut }).ToList();
        if (Plan is not null) wire["plan"] = new { text = Plan.Text, cut = Plan.Cut };
        return wire;
    }
}

/// <summary>A plan the agent wants an answer to. ACP has no request for one, so the answer is the user's next message.</summary>
/// <param name="Cut">The plan was longer than is kept: what is shown is its beginning.</param>
public sealed record ChatPlan(string Text, bool Cut)
{
    public const int MaxChars = 128 * 1024;
    public static ChatPlan Of(string text) => text.Length <= MaxChars ? new(text, false) : new(text[..Cuts.Before(text, MaxChars)], true);
}

/// <summary>One file as a call changed it: the lines that differ and three around them, not the file.</summary>
/// <param name="Before">Null for a new file.</param>
/// <param name="Cut">There was more to the change than is kept.</param>
public sealed record ChatFileChange(string Path, string? Before, string After, bool Cut)
{
    /// <summary>Kept of each side of one change.</summary>
    public const int MaxSideChars = 32 * 1024;
    public const int MaxFiles = 20;
    private const int Around = 3;

    public static ChatFileChange Of(string path, string? before, string after)
    {
        if (before is not null) (before, after) = WithoutCommon(before, after);
        var cut = before?.Length > MaxSideChars || after.Length > MaxSideChars;
        return new ChatFileChange(path, before is null ? null : Side(before), Side(after), cut);
    }

    private static string Side(string s)
    {
        if (s.Length <= MaxSideChars) return s;
        var line = s.LastIndexOf('\n', MaxSideChars - 1);
        return line > 0 ? s[..(line + 1)] : s[..Cuts.Before(s, MaxSideChars)];
    }

    /// <summary>
    /// Both without the lines they share at the start and at the end, but for the nearest ones. By position in the two texts:
    /// they can be as long as a message, so nothing is copied before it is cut.
    /// </summary>
    private static (string, string) WithoutCommon(string before, string after)
    {
        var shared = before.AsSpan().CommonPrefixLength(after.AsSpan());
        var start = shared == before.Length && shared == after.Length ? shared : LineStart(before, shared);

        var end = 0;
        while (end < Math.Min(before.Length, after.Length) - start && before[^(end + 1)] == after[^(end + 1)]) end++;
        // Whole lines only: the first place in the shared end at which a line begins in both.
        if (!(BeginsLine(before, before.Length - end) && BeginsLine(after, after.Length - end)))
        {
            var next = before.IndexOf('\n', before.Length - end);
            end = next < 0 ? 0 : before.Length - next - 1;
        }

        var from = start;
        for (var i = 0; i < Around && from > 0; i++) from = LineStart(before, from - 1);
        var to = before.Length - end;
        for (var i = 0; i < Around && to < before.Length; i++)
            to = before.IndexOf('\n', to) is var next and >= 0 ? next + 1 : before.Length;
        return (before[from..to], after[from..(after.Length - (before.Length - to))]);
    }

    private static bool BeginsLine(string s, int at) => at == 0 || s[at - 1] == '\n';

    /// <summary>Where the line that holds position <paramref name="at"/> begins.</summary>
    private static int LineStart(string s, int at) => at == 0 ? 0 : s.LastIndexOf('\n', at - 1) + 1;
}

/// <summary>What a call prints, kept to its beginning and its end: an error stands last, what ran stands first.</summary>
internal sealed class CallOutput
{
    public const int HeadChars = 4 * 1024;
    public const int TailChars = 12 * 1024;

    private string _head = "";
    private string _tail = "";
    private long _omitted;

    public void Add(string text)
    {
        if (_tail.Length == 0 && _head.Length < HeadChars)
        {
            var take = text.Length <= HeadChars - _head.Length ? text.Length : Cuts.Before(text, HeadChars - _head.Length);
            _head += text[..take];
            text = text[take..];
        }
        if (text.Length == 0) return;
        var tail = _tail + text;
        var drop = tail.Length <= TailChars ? 0 : tail.Length - TailChars;
        if (drop < tail.Length && char.IsLowSurrogate(tail[drop])) drop++;
        _omitted = _omitted + drop;
        _tail = tail[drop..];
    }

    public bool Any => _head.Length > 0;
    public long Omitted => _omitted;
    public string Text => _omitted == 0 ? _head + _tail : $"{_head}\n…\n{_tail}";
}

internal static class Cuts
{
    /// <summary>Where to cut at or before <paramref name="at"/> without halving a character.</summary>
    public static int Before(string s, int at) => at > 0 && at < s.Length && char.IsLowSurrogate(s[at]) ? at - 1 : at;
}
