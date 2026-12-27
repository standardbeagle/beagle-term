using BeagleTerm.PowerShell;

namespace BeagleTerm.SessionServer.Enhanced;

/// <summary>The rule that takes a typed line, and what it would run.</summary>
/// <param name="View">The view to open, or null for a rule that runs the user's own line.</param>
/// <param name="Run">The user's line with its arguments put in, for a rule without a view.</param>
/// <param name="Enter">What Enter does with this line; the other key does the opposite.</param>
internal sealed record EnhancedMatch(string RuleId, string Title, ViewCall? View, string? Run, EnhancedChoice Enter)
{
    public EnhancedChoice Other => Enter == EnhancedChoice.Enhanced ? EnhancedChoice.Standard : EnhancedChoice.Enhanced;

    /// <summary>Other commands run first and may change what the view is asked about, so its own turn asks.</summary>
    public bool AskInTurn { get; init; }

    /// <summary>Git did not say in time whether the view stands for the line.</summary>
    public bool Unchecked { get; init; }

    /// <summary>The line to run instead of the typed one, and whether it is a bash line.</summary>
    internal (string Line, bool BashMode) LineIn(string cwd, bool bashMode) => View is { } view ? (view.LineIn(cwd), false) : (Run!, bashMode);
}

/// <summary>
/// Whether a line the user typed opens something better than its standard command: the one place that decides it, on
/// the host the line runs on, for bash and PowerShell lines alike.
///
/// <para>
/// Only one simple command with fixed words can match (<see cref="TypedCommandWords"/>); a pipeline, a redirection, a
/// variable or an argument no rule foresaw is left to the shell exactly as typed. Of the rules that match, the one that
/// fixes the most words wins, and on a tie the user's own rule beats a built-in one, so a user rule that keeps
/// <c>git log --oneline</c> standard is an exception to the rule for <c>git log</c>. A user's rule for an alias by the
/// name typed (<c>gs</c>) comes before any rule for what the alias stands for.
/// </para>
/// </summary>
internal static class EnhancedCommands
{
    /// <summary>The rule for this line, or null when the standard command runs whichever key was pressed.</summary>
    internal static EnhancedMatch? Match(string line, bool bashMode, EnhancedRules rules, Func<SessionCommandAliases> aliases, bool? windows = null)
    {
        // The words first: most lines are not one plain command, and reading the aliases takes the session's runspace.
        if (TypedCommandWords.Read(line, bashMode, SessionCommandAliases.None) is null) return null;
        if (TypedCommandWords.Read(line, bashMode, aliases()) is not { } words) return null;
        var ignoreCase = !bashMode || (windows ?? OperatingSystem.IsWindows());
        var git = GitWords(words.Expanded, ignoreCase);

        EnhancedRule? best = null;
        EnhancedMatch? found = null;
        (int, int, int, int) rank = default;
        var typedAlias = words.Expanded.Count == 0 || !CommandPattern.SameName(words.Typed[0], words.Expanded[0], ignoreCase);
        foreach (var rule in rules.Rules)
        {
            var choice = rules.Effective(rule);
            if (choice == EnhancedChoice.Off) continue;
            foreach (var pattern in rule.Patterns)
            {
                var named = typedAlias && !rule.BuiltIn && pattern.Match(words.Typed, ignoreCase) is not null;
                var place = (named ? 1 : 0, pattern.Literals, rule.BuiltIn ? 0 : 1, pattern.Tightness);
                if (best is not null && place.CompareTo(rank) <= 0) continue;
                if (Take(rule, pattern) is not { } taken) continue;
                (best, found, rank) = (rule, taken.Does, place);
            }

            // Null: the rule does not take the line. Does = null: it does, to keep it standard.
            (EnhancedMatch? Does, bool Taken)? Take(EnhancedRule r, CommandPattern pattern)
            {
                var args = (r.BuiltIn ? null : pattern.Match(words.Typed, ignoreCase)) ?? pattern.Match(words.Expanded, ignoreCase);
                IReadOnlyList<string> directories = [];
                // `git -C path status` is `git status` somewhere else: a view can open there, and an exception holds there.
                if (args is null && git is { } elsewhere && r.Run is null && pattern.Match(elsewhere.Words, ignoreCase) is { } there)
                    (args, directories) = (there, elsewhere.Directories);
                if (args is null) return null;
                if (r.KeepsStandard) return (null, true);
                if (r.View is { } view)
                    return view.Read(args) is { } call
                        ? (new EnhancedMatch(r.Id, r.Title, call with { Directories = directories }, null, choice), true)
                        : null;
                var run = r.Run!.Replace(EnhancedRules.ArgsWord, string.Join(' ', args.Select(a => TypedCommandWords.Quote(a, bashMode))), StringComparison.Ordinal);
                return (new EnhancedMatch(r.Id, run, null, run, choice), true);
            }
        }
        return found;
    }

    /// <summary><c>git</c> with its leading <c>-C path</c> options taken off, or null when there are none.</summary>
    private static (IReadOnlyList<string> Words, IReadOnlyList<string> Directories)? GitWords(IReadOnlyList<string> words, bool ignoreCase)
    {
        if (words.Count < 4 || !CommandPattern.SameName(words[0], "git", ignoreCase)) return null;
        var at = 1;
        var directories = new List<string>();
        // A `~` is the shell's to expand, and whether it does depends on the shell, so such a line is left to it.
        for (; at + 1 < words.Count && words[at] == "-C" && !words[at + 1].StartsWith('~'); at += 2) directories.Add(words[at + 1]);
        return directories.Count == 0 ? null : ([words[0], .. words.Skip(at)], directories);
    }
}
