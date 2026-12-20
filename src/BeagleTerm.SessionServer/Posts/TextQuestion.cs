using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The ONE rule for "this agent ended its turn on a question to the user, in its terminal's text". Such a question
/// scrolls away, has no options to press, and reaches neither the questions queue nor the phone as a card. The agent
/// is told so once, through its Stop hook (<c>turn.report {event: "stop", said, canContinue}</c> answers
/// <c>nudge</c>), and posts the question as a card instead. The hook passes facts; this decides.
/// </summary>
internal static partial class TextQuestion
{
    /// <summary>A closing question stands near the end; one further up was answered or overtaken by what follows it.</summary>
    internal const int TailChars = 700;
    internal const int MaxSaidChars = 16 * 1024;
    internal const int MaxQuotedChars = 160;

    /// <summary>The question to the user the message ends on, or null. Code, quotations and quoted lines do not count.</summary>
    internal static string? Find(string? said)
    {
        if (string.IsNullOrWhiteSpace(said)) return null;
        var text = said.Length > MaxSaidChars ? said[^MaxSaidChars..] : said;
        text = CodeBlock().Replace(text, " ");
        text = Quoted().Replace(text, "quoted");
        text = string.Join('\n', text.Split('\n').Where(l => !l.TrimStart().StartsWith('>'))).Trim();
        if (text.Length > TailChars) text = text[^TailChars..];
        string? found = null;
        foreach (Match m in Question().Matches(text))
        {
            // Addressed to the user, the last thing said, or answered with a recommendation ("Merge both? I recommend yes.").
            // Anything else is the agent asking itself ("Why the 502? The host had died.").
            var after = text[(m.Index + m.Length)..];
            if (ToUser().IsMatch(m.Value) || after.Trim(' ', '\n', '*', '_', ')', ']').Length == 0 || Recommends().IsMatch(after))
                found = m.Value;
        }
        if (found is null) return null;
        found = Space().Replace(found, " ").Trim(' ', '*', '_', '-', '#');
        return found.Length > MaxQuotedChars ? "…" + found[^MaxQuotedChars..] : found;
    }

    /// <summary>What the agent is told: what to do, and when to leave it.</summary>
    internal static string Nudge(string question) =>
        $"You ended your turn on a question in terminal text: \"{question}\". The user is often not looking at this terminal, "
        + "and text cannot be answered with a press or from the phone. Post it as a card now: one decision -> notice_post with "
        + "question.options (the question itself as the title, the recommended option first with a one-line why); several -> "
        + "interview_ask, one card each. Without those tools: bctl ask. Post every decision your message left open, then end your "
        + "turn with one line saying the question is waiting in BeagleTerm; do not repeat your message. If it needs no decision "
        + "(a rhetorical question, or one only a free-text chat reply can answer), end your turn without posting.";

    [GeneratedRegex("```.*?(```|$)|`[^`\n]*`", RegexOptions.Singleline)]
    private static partial Regex CodeBlock();

    [GeneratedRegex("\"[^\"\n]{1,300}\"|\u201c[^\u201d\n]{1,300}\u201d")]
    private static partial Regex Quoted();

    /// <summary>One sentence ending in a question mark that ends a word group (so not a URL's query).</summary>
    [GeneratedRegex(@"[^.!?\n]+\?(?=[\s*_)\]]|$)")]
    private static partial Regex Question();

    [GeneratedRegex(@"\b(you|your|I|we|me|us|which|want|ok|okay|should|shall|go ahead|proceed|or)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ToUser();

    [GeneratedRegex(@"\b(I recommend|I(['\u2019]d| would) (say|recommend|suggest|keep|go)|my recommendation|recommended)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Recommends();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
