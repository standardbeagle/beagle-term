using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a terminal program is doing, decided in the daemon so it holds with the GUI closed and for a
/// pane whose xterm was never created. The vocabulary matches the GUI's activity states
/// (<c>activity-state.ts</c>): <see cref="NeedsInput"/> is "I am blocked on you".
///
/// <para>
/// Deliberately conservative. A false <see cref="NeedsInput"/> trains a user to ignore the indicator,
/// and a missed one costs one glance at the pane, so anything uncertain answers
/// <see cref="Unknown"/>. A program with no rule here can never be reported as needing input, and a
/// match needs BOTH a question and its answer choices on the live end of the screen, with the output
/// quiet — a streaming reply that happens to quote "Do you want to proceed?" is still moving.
/// </para>
/// <para>
/// The rules are a table keyed by executable name, not logic: adding an agent CLI is one row. They
/// were written from each CLI's published prompt wording and are pinned by synthetic screens in
/// <c>ActivityClassifierTests</c>; a real capture should replace a synthetic one when a CLI changes.
/// </para>
/// </summary>
internal static class ActivityClassifier
{
    public const string NeedsInput = "needs-input";
    public const string Working = "working";
    public const string Idle = "idle";
    public const string Unknown = "unknown";

    /// <summary>Output must have been quiet this long before a prompt is believed.</summary>
    internal static readonly TimeSpan QuietBeforePrompt = TimeSpan.FromMilliseconds(1200);

    /// <summary>Quiet this long after output is "idle" for a program we have rules for.</summary>
    internal static readonly TimeSpan QuietBeforeIdle = TimeSpan.FromSeconds(4);

    /// <summary>How much of the end of the screen is inspected. A prompt sits at the cursor.</summary>
    internal const int InspectedLines = 14;

    internal sealed record Verdict(string State, string? Evidence = null)
    {
        public static readonly Verdict UnknownVerdict = new(Unknown);
    }

    /// <summary>
    /// A prompt is recognised by a question line AND a choice line. Requiring both is what keeps a
    /// quoted question in streamed prose from matching.
    /// </summary>
    private sealed record Rule(Regex Question, Regex Choice);

    private static Regex R(string pattern) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly IReadOnlyDictionary<string, Rule[]> Rules =
        new Dictionary<string, Rule[]>(StringComparer.OrdinalIgnoreCase)
        {
            // Claude Code: "Do you want to proceed?" / "Do you want to make this edit to x?" over a
            // numbered list whose first choice is "Yes".
            ["claude"] =
            [
                new(R(@"\bDo you want to\b[^\n]*\?"), R(@"^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
            ],

            // Codex CLI: "Would you like to run the following command?" with "Yes, proceed (y)".
            ["codex"] =
            [
                new(R(@"\bWould you like to\b[^\n]*\?"), R(@"\bYes, proceed\b|\(y\)\s*$|^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
            ],

            // Gemini CLI: "Allow execution of: 'x'?" / "Apply this change?" with Allow once/always.
            ["gemini"] =
            [
                new(R(@"\b(?:Allow execution|Apply this change|Do you want to)\b[^\n]*\?"),
                    R(@"\bAllow (?:once|always|for this session)\b|^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
            ],
        };

    /// <summary>
    /// Agent CLIs recognised in a pane even without prompt rules: they report working and idle from how
    /// recently they wrote, and never needs-input (a program with no rule cannot claim that). The ones with
    /// rules above are agents too.
    /// </summary>
    private static readonly HashSet<string> RulelessAgents = new(StringComparer.OrdinalIgnoreCase)
        { "opencode", "copilot", "kimi", "goose", "aider", "amp", "crush", "cursor-agent", "qwen" };

    /// <summary>Is this executable name an agent CLI this daemon can follow?</summary>
    internal static bool IsAgentProgram(string? name) =>
        !string.IsNullOrEmpty(name) && (Rules.ContainsKey(name) || RulelessAgents.Contains(name));

    /// <summary>The names the table has rules for, for tests and diagnostics.</summary>
    internal static IEnumerable<string> KnownPrograms => Rules.Keys;

    /// <summary>The executable name a command line starts with, without directory or extension.</summary>
    internal static string? ProgramName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        string first;
        if (trimmed[0] is '"' or '\'' && trimmed.IndexOf(trimmed[0], 1) is var close and > 0)
            first = trimmed[1..close];
        else if (Regex.Match(trimmed, @"^.*?\.(?:exe|cmd|bat|com)(?=\s|$)", RegexOptions.IgnoreCase,
                     TimeSpan.FromMilliseconds(250)) is { Success: true } ext)
            first = ext.Value; // an unquoted path with spaces ends at its executable extension
        else
            first = trimmed.Split(' ', 2)[0];
        var name = Path.GetFileNameWithoutExtension(first.Replace('\\', '/'));
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// Does the end of the screen show a prompt for this program? The text-only half of the decision,
    /// separable from the clock so it can be cached against the output that produced it.
    /// </summary>
    internal static Verdict MatchPrompt(string? command, string? screenTail)
    {
        if (string.IsNullOrEmpty(screenTail) || ProgramName(command) is not { } program)
            return Verdict.UnknownVerdict;
        if (!Rules.TryGetValue(program, out var rules))
            return RulelessAgents.Contains(program) ? new Verdict(Idle) : Verdict.UnknownVerdict;

        var lines = screenTail.Split('\n');
        var live = lines.Length > InspectedLines ? lines[^InspectedLines..] : lines;
        var text = string.Join('\n', live);

        foreach (var rule in rules)
        {
            try
            {
                // The question must be matched on the same live region as its choices, and the LAST
                // question wins: an old, answered prompt scrolled up does not count.
                var questions = rule.Question.Matches(text);
                if (questions.Count == 0) continue;

                var last = questions[^1];
                var after = text[last.Index..];
                if (rule.Choice.IsMatch(after) || ChoiceOnAnyLine(rule.Choice, after))
                    return new Verdict(NeedsInput, last.Value.Trim());
            }
            catch (RegexMatchTimeoutException)
            {
                // A pathological screen must cost a bounded 250ms and fall back to "unknown".
                return Verdict.UnknownVerdict;
            }
        }

        return new Verdict(Idle);
    }

    private static bool ChoiceOnAnyLine(Regex choice, string text) =>
        text.Split('\n').Any(l => choice.IsMatch(l));

    /// <summary>
    /// Combines the prompt match with how long the program has been quiet. <paramref name="sinceOutput"/>
    /// is null when it has never written anything.
    /// </summary>
    internal static Verdict Decide(Verdict match, TimeSpan? sinceOutput)
    {
        if (match.State == Unknown) return match;
        if (sinceOutput is not { } quiet) return Verdict.UnknownVerdict;

        if (quiet < QuietBeforePrompt) return new Verdict(Working);
        if (match.State == NeedsInput) return match;
        return quiet >= QuietBeforeIdle ? new Verdict(Idle) : new Verdict(Working);
    }
}
