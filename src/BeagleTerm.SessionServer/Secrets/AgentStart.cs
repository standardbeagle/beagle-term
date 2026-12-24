namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// Whether a command starts an agent CLI (<c>claude</c>, <c>codex</c>, <c>agy</c>…): the ONE rule that keeps the
/// <c>auto</c> secrets out of its environment (SPEC §5.3). Read from the command alone, before the start: an environment
/// can't be taken back from a running program.
/// </summary>
/// <remarks>
/// It sees through what only passes the environment on: <c>env NAME=value</c>, <c>bctl secret run … --</c>, <c>nice</c>
/// and its like, and a shell given its commands (<c>bash -lc "claude"</c>). An agent typed into a shell that already runs
/// is not started here: it has the shell's environment, <c>auto</c> secrets included.
/// </remarks>
internal static class AgentStart
{
    private static readonly HashSet<string> Wrappers = new(StringComparer.OrdinalIgnoreCase)
        { "env", "exec", "command", "nice", "nohup", "setsid", "time", "stdbuf", "timeout", "ionice" };

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
        { "sh", "bash", "dash", "zsh", "fish", "ksh", "ash", "cmd", "powershell", "pwsh", "ps-bash" };

    /// <summary>The agent <paramref name="command"/> starts, or null.</summary>
    public static string? Agent(string command, IReadOnlyList<string>? args) =>
        args is null or { Count: 0 } && command.Contains(' ') && ActivityClassifier.ProgramName(command) is { } program
            ? ActivityClassifier.IsAgentProgram(program) ? program : OfScript(command, 0)
            : Of([command, .. args ?? []], 0);

    private static string? Of(IReadOnlyList<string> words, int depth)
    {
        if (depth > 4) return null;
        var at = 0;
        while (at < words.Count)
        {
            if (AgentProcessDetector.Match(new AgentProcessDetector.ProcInfo(0, 0, words[at], [.. words.Skip(at + 1)])) is { } agent) return agent;
            var name = ActivityClassifier.ProgramName(words[at]) ?? "";
            if (name is "bctl" or "beaglectl")
            {
                // `bctl secret run NAME -- claude`: what stands after the first `--` is what starts.
                while (at < words.Count && words[at] != "--") at++;
                at++;
            }
            else if (Wrappers.Contains(name)) at = AfterWrapper(words, at + 1);
            else return Shells.Contains(name) ? OfShell(words, at + 1, depth) : null;
        }
        return null;
    }

    /// <summary>Past a wrapper's options, assignments and numbers (<c>-n 5</c>, <c>FOO=1</c>, <c>30s</c>) to the program.</summary>
    private static int AfterWrapper(IReadOnlyList<string> words, int at)
    {
        for (; at < words.Count; at++)
        {
            var word = words[at];
            if (word is "-u" or "-C" or "--unset" or "--chdir") at++;
            else if (word.Length > 0 && word[0] != '-' && !char.IsAsciiDigit(word[0]) && SpawnCommandResolver.SplitAssignment(word) is null)
                return at;
        }
        return at;
    }

    private static string? OfShell(IReadOnlyList<string> words, int at, int depth)
    {
        for (; at < words.Count; at++)
        {
            var option = words[at];
            var takesCommand = option.Equals("/c", StringComparison.OrdinalIgnoreCase) || option.Equals("/k", StringComparison.OrdinalIgnoreCase)
                || option.Equals("-Command", StringComparison.OrdinalIgnoreCase)
                || (option.Length is >= 2 and <= 5 && option[0] == '-' && option[1] != '-' && option[^1] == 'c');
            if (takesCommand) return OfScript(string.Join(' ', words.Skip(at + 1)), depth);
        }
        return null;
    }

    /// <summary>
    /// Any command of a script line. Split without a shell's grammar, so a quoted <c>;</c> splits too: the mistake that
    /// makes is an agent named in a text, and withholding there costs a <c>bctl secret run</c>, not a leaked key.
    /// </summary>
    private static string? OfScript(string script, int depth)
    {
        foreach (var part in script.Split([';', '&', '|', '\n', '(', ')', '{', '}'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var words = part.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('"', '\''))
                .SkipWhile(w => SpawnCommandResolver.SplitAssignment(w) is not null).Where(w => w.Length > 0).ToList();
            if (words.Count > 0 && Of(words, depth + 1) is { } agent) return agent;
        }
        return null;
    }
}
