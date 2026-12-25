namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// Whether a command starts an agent CLI (<c>claude</c>, <c>codex</c>, <c>agy</c>…): the ONE rule that keeps the
/// <c>auto</c> secrets out of its environment (SPEC §5.3). Read from the command alone, before the start: an environment
/// can't be taken back from a running program.
/// </summary>
/// <remarks>
/// It sees through what only passes the environment on: <c>env NAME=value</c>, <c>bctl secret run … --</c>, <c>nice</c>
/// and its like, the queue a launch is put in (<c>tman run … --</c>), a package runner (<c>npx @openai/codex</c>) and a shell
/// given its commands (<c>bash -lc "claude"</c>). An agent typed into a shell that already runs
/// is not started here: it has the shell's environment, <c>auto</c> secrets included.
/// </remarks>
internal static class AgentStart
{
    /// <summary>What only passes the environment on, each with its options that take the next word as their value.</summary>
    private static readonly Dictionary<string, string[]> Wrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["env"] = ["-u", "--unset", "-C", "--chdir"], ["exec"] = ["-a"], ["command"] = [], ["nice"] = ["-n", "--adjustment"],
        ["nohup"] = [], ["setsid"] = [], ["time"] = ["-f", "--format", "-o", "--output"],
        ["stdbuf"] = ["-i", "--input", "-o", "--output", "-e", "--error"],
        ["timeout"] = ["-s", "--signal", "-k", "--kill-after"], ["ionice"] = ["-c", "--class", "-n", "--classdata"],
    };

    /// <summary>What starts the program that stands after its first <c>--</c>. BeagleTerm puts <c>tman run</c> before a launch itself.</summary>
    private static readonly HashSet<string> Runners = new(StringComparer.OrdinalIgnoreCase) { "bctl", "beaglectl", "tman" };

    /// <summary>What starts a CLI by its package or script, and the words that may stand before that.</summary>
    private static readonly HashSet<string> PackageRunners = new(StringComparer.OrdinalIgnoreCase)
        { "npx", "bunx", "pnpx", "npm", "pnpm", "yarn", "bun", "deno", "node" };

    private static readonly HashSet<string> RunnerVerbs = new(StringComparer.OrdinalIgnoreCase) { "run", "exec", "dlx", "x" };

    /// <summary>Packages that are not named as the agent they hold.</summary>
    private static readonly Dictionary<string, string> Packages = new(StringComparer.OrdinalIgnoreCase)
        { ["claude-code"] = "claude", ["gemini-cli"] = "gemini", ["qwen-code"] = "qwen" };

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
        { "sh", "bash", "dash", "zsh", "fish", "ksh", "ash", "cmd", "ps-bash" };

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
            if (PackageRunners.Contains(name)) return OfPackage(words, at + 1);
            if (Runners.Contains(name))
            {
                // `bctl secret run NAME -- claude`: what stands after the first `--` is what starts.
                while (at < words.Count && words[at] != "--") at++;
                at++;
            }
            else if (Wrappers.TryGetValue(name, out var valued)) at = AfterWrapper(words, at + 1, valued);
            else if (name.ToLowerInvariant() is "powershell" or "pwsh") return OfPowerShell(words, at + 1, depth);
            else return Shells.Contains(name) ? OfShell(words, at + 1, depth) : null;
        }
        return null;
    }

    /// <summary>Past a wrapper's options, assignments and numbers (<c>-s KILL</c>, <c>FOO=1</c>, <c>30s</c>) to the program.</summary>
    private static int AfterWrapper(IReadOnlyList<string> words, int at, string[] valued)
    {
        for (; at < words.Count; at++)
        {
            var word = words[at];
            if (valued.Contains(word)) at++;
            else if (word.Length > 0 && word[0] != '-' && !char.IsAsciiDigit(word[0]) && SpawnCommandResolver.SplitAssignment(word) is null)
                return at;
        }
        return at;
    }

    /// <summary>The agent a package runner is told to start, by package (<c>@openai/codex@latest</c>) or by the package's script.</summary>
    private static string? OfPackage(IReadOnlyList<string> words, int at)
    {
        while (at < words.Count && (words[at].StartsWith('-') || RunnerVerbs.Contains(words[at]))) at++;
        if (at >= words.Count) return null;
        // Without a version: "codex@latest", but not the scope's own "@openai".
        var parts = words[at].Split('/', '\\').Select(p => (p.IndexOf('@', Math.Min(1, p.Length)) is var v && v > 0) ? p[..v] : p).ToList();
        foreach (var part in parts)
            if (Packages.TryGetValue(part, out var agent)) return agent;
        return ActivityClassifier.IsAgentProgram(parts[^1]) ? parts[^1] : null;
    }

    /// <summary>PowerShell takes any beginning of an option's name, in any case: <c>-c</c>, <c>-Command</c>, <c>-f</c>, <c>-File</c>.</summary>
    private static string? OfPowerShell(IReadOnlyList<string> words, int at, int depth)
    {
        for (; at < words.Count; at++)
        {
            if (words[at] is not ['-' or '/', _, ..]) continue;
            var option = words[at][1..];
            if ("Command".StartsWith(option, StringComparison.OrdinalIgnoreCase)
                || option.Equals("CommandWithArgs", StringComparison.OrdinalIgnoreCase) || option.Equals("cwa", StringComparison.OrdinalIgnoreCase))
                return OfScript(string.Join(' ', words.Skip(at + 1)), depth);
            if ("File".StartsWith(option, StringComparison.OrdinalIgnoreCase)) return Of([.. words.Skip(at + 1)], depth + 1);
        }
        return null;
    }

    private static string? OfShell(IReadOnlyList<string> words, int at, int depth)
    {
        for (; at < words.Count; at++)
        {
            var option = words[at];
            var takesCommand = option.Equals("/c", StringComparison.OrdinalIgnoreCase) || option.Equals("/k", StringComparison.OrdinalIgnoreCase)
                || (option.Length is >= 2 and <= 5 && option[0] == '-' && option[1] != '-' && option[^1] == 'c');
            if (takesCommand) return OfScript(string.Join(' ', words.Skip(at + 1)), depth);
        }
        return null;
    }

    /// <summary>
    /// Any command of a script line, read twice: with its quotes, so a path or value with a space stays one word, and
    /// without a shell's grammar, so what stands inside quotes counts too. The mistake the second makes is an agent named
    /// in a text, and withholding there costs a <c>bctl secret run</c>, not a leaked key.
    /// </summary>
    private static string? OfScript(string script, int depth)
    {
        // A Windows path with a space, as cmd gets it: ""C:\Program Files\nodejs\claude.cmd" --resume".
        if (ActivityClassifier.ProgramName(script.Replace('"', ' ')) is { } program && ActivityClassifier.IsAgentProgram(program)) return program;
        foreach (var command in QuotedCommands(script))
            if (OfWords(command, depth) is { } agent) return agent;
        foreach (var part in script.Split([';', '&', '|', '\n', '(', ')', '{', '}'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var words = part.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('"', '\''));
            if (OfWords(words, depth) is { } agent) return agent;
        }
        return null;
    }

    private static string? OfWords(IEnumerable<string> command, int depth)
    {
        var words = command.SkipWhile(w => SpawnCommandResolver.SplitAssignment(w) is not null).Where(w => w.Length > 0).ToList();
        return words.Count > 0 ? Of(words, depth + 1) : null;
    }

    /// <summary>The script's commands as words, split only outside quotes. A quote left open reaches to the end.</summary>
    private static List<List<string>> QuotedCommands(string script)
    {
        List<List<string>> commands = [[]];
        var word = new System.Text.StringBuilder();
        var quote = '\0';
        void EndWord()
        {
            if (word.Length > 0) commands[^1].Add(word.ToString());
            word.Clear();
        }
        foreach (var c in script)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0'; else word.Append(c);
            }
            else if (c is '"' or '\'') quote = c;
            else if (c is ' ' or '\t') EndWord();
            else if (c is ';' or '&' or '|' or '\n' or '(' or ')' or '{' or '}')
            {
                EndWord();
                commands.Add([]);
            }
            else word.Append(c);
        }
        EndWord();
        return commands;
    }
}
