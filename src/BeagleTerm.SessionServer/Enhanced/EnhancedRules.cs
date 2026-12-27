using System.Text.Json;

namespace BeagleTerm.SessionServer.Enhanced;

/// <summary>What a key does with a line a rule matched.</summary>
internal enum EnhancedChoice { Enhanced, Standard, Off }

/// <summary>
/// One rule: the lines it takes, and what runs instead. Exactly one of <see cref="View"/> and <see cref="Run"/> is set,
/// or neither for a rule that keeps its lines standard.
/// </summary>
internal sealed record EnhancedRule(string Id, IReadOnlyList<CommandPattern> Patterns)
{
    public bool BuiltIn { get; init; }
    public EnhancedView? View { get; init; }
    /// <summary>The user's line, <c>{args}</c> standing for what the wildcards took.</summary>
    public string? Run { get; init; }
    /// <summary>What this rule was set to; null follows the general setting.</summary>
    public EnhancedChoice? Choice { get; init; }
    public bool KeepsStandard => View is null && Run is null;
    public string Title => View?.Title ?? Run ?? "Standard command";
}

/// <summary>Something wrong in the user's rules, in words for the user. <paramref name="Rule"/> is its id or its place in the list.</summary>
internal sealed record EnhancedProblem(string? Rule, string Message);

/// <summary>
/// The enhanced-command rules in force: the built-in ones with the user's changes to them, then the user's own.
///
/// <para>
/// The stored text holds only what the user changed (<c>{version, enter, choices, rules}</c>, docs/features/enhanced-commands.md),
/// so a new built-in rule reaches everyone. This is its one reader. A part that cannot be used is left out and named in
/// <see cref="Problems"/>; text that cannot be read at all, or that a newer version wrote, leaves the built-in rules in
/// force and says so.
/// </para>
/// </summary>
internal sealed class EnhancedRules
{
    internal const int Version = 1;
    internal const int MaxChars = 64 * 1024;
    internal const int MaxRules = 200;
    internal const int MaxTextChars = 1000;
    internal const string ArgsWord = "{args}";

    private EnhancedRules() { }

    /// <summary>False when the stored text was not used at all, so it must not be edited or written over.</summary>
    public bool Readable { get; private init; } = true;
    public EnhancedChoice Enter { get; private set; } = EnhancedChoice.Enhanced;
    public IReadOnlyList<EnhancedRule> Rules { get; private set; } = [];
    public IReadOnlyList<EnhancedProblem> Problems { get; private set; } = [];

    private static readonly EnhancedRule[] BuiltIns =
    [
        BuiltIn("git-status", "git-status", "git status ..."),
        BuiltIn("git-log", "git-graph", "git log ..."),
        BuiltIn("git-blame", "git-blame", "git blame ..."),
        BuiltIn("git-conflicts", "git-conflicts", "git mergetool", "git merge --continue", "git rebase --continue",
            "git cherry-pick --continue", "git revert --continue"),
        BuiltIn("git-rebase", "git-history", "git rebase ..."),
    ];

    private static EnhancedRule BuiltIn(string id, string view, params string[] patterns) =>
        new(id, [.. patterns.Select(p => CommandPattern.Parse(p, out _)!)]) { BuiltIn = true, View = EnhancedView.Find(view)! };

    /// <summary>What the stored choice amounts to for one rule.</summary>
    public EnhancedChoice Effective(EnhancedRule rule) => rule.Choice ?? Enter;

    internal static EnhancedRules Read(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return new EnhancedRules { Rules = BuiltIns };
        if (stored.Length > MaxChars) return Unusable("Your rules are too large to read, so only the built-in rules are used.");
        try
        {
            using var document = JsonDocument.Parse(stored);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var v) || !v.TryGetInt32OrFalse(out var version) || version < 1)
                return Unusable("Your rules could not be read, so only the built-in rules are used.");
            if (version > Version)
                return Unusable("Your rules were saved by a newer version of BeagleTerm, so only the built-in rules are used.");
            return ReadVersion1(root);
        }
        catch (JsonException)
        {
            return Unusable("Your rules could not be read, so only the built-in rules are used.");
        }
    }

    private static EnhancedRules Unusable(string message) =>
        new() { Readable = false, Rules = BuiltIns, Problems = [new EnhancedProblem(null, message)] };

    private static EnhancedRules ReadVersion1(JsonElement root)
    {
        var problems = new List<EnhancedProblem>();
        var result = new EnhancedRules();

        if (root.TryGetProperty("enter", out var enter))
        {
            if (Choice(enter) is EnhancedChoice.Enhanced or EnhancedChoice.Standard) result.Enter = Choice(enter)!.Value;
            else problems.Add(new(null, "What Enter does must be \"enhanced\" or \"standard\"; \"enhanced\" is used."));
        }

        var choices = new Dictionary<string, EnhancedChoice>(StringComparer.Ordinal);
        if (root.TryGetProperty("choices", out var stored))
        {
            if (stored.ValueKind != JsonValueKind.Object) problems.Add(new(null, "The choices for the built-in rules could not be read, so they are not used."));
            else
                foreach (var entry in stored.EnumerateObject())
                {
                    var name = Clip(entry.Name);
                    if (BuiltIns.All(b => b.Id != entry.Name)) problems.Add(new(name, "There is no built-in rule with this name."));
                    else if (Choice(entry.Value) is { } choice) choices[entry.Name] = choice;
                    else problems.Add(new(name, ChoiceProblem));
                }
        }
        var rules = BuiltIns.Select(b => choices.TryGetValue(b.Id, out var c) ? b with { Choice = c } : b).ToList();

        if (root.TryGetProperty("rules", out var own))
        {
            if (own.ValueKind != JsonValueKind.Array) problems.Add(new(null, "Your own rules could not be read, so they are not used."));
            else
            {
                var ids = new HashSet<string>(BuiltIns.Select(b => b.Id), StringComparer.Ordinal);
                var place = 0;
                foreach (var item in own.EnumerateArray())
                {
                    if (++place > MaxRules) { problems.Add(new(null, $"Only the first {MaxRules} of your rules are used.")); break; }
                    var rule = ReadRule(item, place, out var name, out var problem);
                    if (rule is not null && !ids.Add(rule.Id)) (rule, problem) = (null, "Another rule already has this id.");
                    if (rule is null) problems.Add(new(name, problem!));
                    else rules.Add(rule);
                }
            }
        }
        result.Rules = rules;
        result.Problems = problems;
        return result;
    }

    private const string ChoiceProblem = "The choice must be \"enhanced\", \"standard\" or \"off\".";

    private static EnhancedRule? ReadRule(JsonElement item, int place, out string name, out string? problem)
    {
        name = $"#{place}";
        problem = null;
        if (item.ValueKind != JsonValueKind.Object) { problem = "This is not a rule."; return null; }
        if (Text(item, "id") is not { Length: > 0 and <= 100 } id || id.Any(char.IsControl)) { problem = "The rule has no id."; return null; }
        name = id;

        if (Text(item, "match") is not { } match || match.Length > MaxTextChars || match.Any(char.IsControl))
        {
            problem = $"The rule needs a command to match, on one line of at most {MaxTextChars} characters.";
            return null;
        }
        if (CommandPattern.Parse(match, out var wrong) is not { } pattern) { problem = $"The command to match {wrong}."; return null; }

        EnhancedChoice? choice = null;
        if (item.TryGetProperty("choice", out var stored) && stored.ValueKind != JsonValueKind.Null && (choice = Choice(stored)) is null)
        {
            problem = ChoiceProblem;
            return null;
        }

        var standard = item.TryGetProperty("standard", out var s) && s.ValueKind == JsonValueKind.True;
        var run = Text(item, "run");
        var view = Text(item, "view");
        if ((standard ? 1 : 0) + (run is null ? 0 : 1) + (view is null ? 0 : 1) != 1)
        {
            problem = "The rule must do one thing: open a view, run a command, or keep the standard command.";
            return null;
        }
        var rule = new EnhancedRule(id, [pattern]) { Choice = choice };
        if (standard) return rule;
        if (view is not null)
        {
            if (EnhancedView.Find(view) is { } known) return rule with { View = known };
            problem = $"There is no view named \"{Clip(view)}\".";
            return null;
        }
        problem = RunProblem(run!, pattern);
        return problem is null ? rule with { Run = run!.Trim() } : null;
    }

    private static string? RunProblem(string run, CommandPattern pattern)
    {
        if (string.IsNullOrWhiteSpace(run) || run.Length > MaxTextChars || run.Any(char.IsControl))
            return $"The command to run must be one line of at most {MaxTextChars} characters.";
        var written = Occurrences(run);
        // Each argument is quoted where it is put in, so inside quotes or joined to other text it would change the line.
        if (written != (CommandPattern.Words(run)?.Count(w => w is { Quoted: false, Text: ArgsWord }) ?? 0))
            return $"{ArgsWord} must stand by itself in the command to run, not inside quotes or joined to other text.";
        if (pattern.HasWildcard && written == 0)
            return $"The command to match takes arguments with * or ..., so the command to run must say where they go with {ArgsWord}.";
        return written > 0 && !pattern.HasWildcard ? $"{ArgsWord} has nothing to stand for: the command to match has no * or ...." : null;
    }

    private static int Occurrences(string run)
    {
        var count = 0;
        for (var at = run.IndexOf(ArgsWord, StringComparison.Ordinal); at >= 0; at = run.IndexOf(ArgsWord, at + 1, StringComparison.Ordinal)) count++;
        return count;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static EnhancedChoice? Choice(JsonElement value) => value.ValueKind != JsonValueKind.String ? null : value.GetString() switch
    {
        "enhanced" => EnhancedChoice.Enhanced,
        "standard" => EnhancedChoice.Standard,
        "off" => EnhancedChoice.Off,
        _ => null,
    };

    private static string Clip(string text) => text.Length <= 100 ? text : text[..100] + "…";
}

file static class JsonNumbers
{
    internal static bool TryGetInt32OrFalse(this JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }
}
