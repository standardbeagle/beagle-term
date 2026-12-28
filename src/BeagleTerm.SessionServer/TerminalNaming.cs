namespace BeagleTerm.SessionServer;

/// <summary>
/// What a terminal is called — THE rule; every surface (the window's panes, rail, Inbox, dock and status bar,
/// the phone, <c>bctl term list</c>, MCP <c>terminal_list</c> / <c>process_list</c>, mailbox senders,
/// consent questions) shows the name this returns and never makes its own (docs/design/terminal-names.md).
///
/// <para>Precedence, first that says something:</para>
/// <list type="number">
/// <item><b>user</b> — a name someone chose (Rename, <c>process.rename</c>, a tmux pane title).</item>
/// <item><b>title</b> — the agent's own session title (OSC 0/2: Claude Code titles its terminal with what the
/// conversation is about), live or remembered for the same conversation (<see cref="TerminalNameMemory"/>).
/// Only for a terminal running an agent: a shell's <c>user@host: ~/dir</c> title is not a name.</item>
/// <item><b>agent</b> — <c>&lt;agent&gt; · &lt;project&gt;</c> (<c>Claude Code · beagle-term</c>).</item>
/// <item><b>command</b> — a shortened command: the program and its arguments.</item>
/// <item><b>shell</b> — the shell's name.</item>
/// </list>
/// <para>The raw command line rides beside the name (<see cref="Result.CommandLine"/>) as detail; it is never the
/// headline when anything above it is known. Pure: the daemon gathers the facts, this orders them.</para>
/// </summary>
internal static class TerminalNaming
{
    public const string SourceUser = "user";
    public const string SourceTitle = "title";
    public const string SourceAgent = "agent";
    public const string SourceCommand = "command";
    public const string SourceShell = "shell";

    /// <summary>The longest name returned; a name is a label, not a sentence.</summary>
    public const int MaxNameChars = 80;

    /// <summary>The longest shortened command (<see cref="SourceCommand"/>).</summary>
    public const int MaxCommandChars = 48;

    /// <param name="Given">A name someone chose for this terminal, or null.</param>
    /// <param name="Title">The window title its program set (OSC 0/2), activity glyph already removed; null for none.</param>
    /// <param name="RememberedTitle">The last real title the same agent conversation had (a resumed one), or null.</param>
    /// <param name="Agent">The agent CLI the daemon found running in it (<c>claude</c>, <c>agy</c>, …), or null.</param>
    /// <param name="Project">The project it was started in (display name), or null.</param>
    /// <param name="Folder">The folder label of a terminal in no project, or null.</param>
    /// <param name="Command">The program it was spawned with.</param>
    /// <param name="Args">Its arguments.</param>
    /// <param name="ShellTitle">A Windows shell's name with its computer, as the start resolved it; null for any other.</param>
    /// <param name="CommandLine">The command and its arguments as <see cref="TerminalNaming.CommandLine"/> writes them, where the caller has them; else they are put together here.</param>
    internal sealed record Facts(
        string? Given, string? Title, string? RememberedTitle, string? Agent, string? Project, string? Folder,
        string? Command, IReadOnlyList<string>? Args, string? ShellTitle = null, string? CommandLine = null);

    /// <param name="Name">What the terminal is called.</param>
    /// <param name="Source">Where the name came from: one of the <c>Source*</c> constants.</param>
    /// <param name="CommandLine">The raw command line, for detail; never the headline when <see cref="Source"/> is not <see cref="SourceCommand"/>.</param>
    internal sealed record Result(string Name, string Source, string CommandLine);

    /// <summary>Names a terminal gets when nobody named it (the window's spawn fallbacks): not a choice.</summary>
    private static readonly HashSet<string> FallbackNames = new(StringComparer.OrdinalIgnoreCase) { "", "shell", "terminal", "(shell)" };

    /// <summary>
    /// The name a person calls each agent the daemon detects — the window's dock table (`dock-identity.ts` AGENT_FACES)
    /// is the single source of these words, and this copy must say exactly what it says
    /// (`terminal-descriptor.test.ts` reads this table and fails on drift). Unknown ones are named by their key.
    /// </summary>
    private static readonly Dictionary<string, string> AgentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "Claude Code", ["agy"] = "Antigravity", ["codex"] = "Codex", ["copilot"] = "Copilot",
        ["gemini"] = "Gemini CLI", ["opencode"] = "opencode", ["aider"] = "Aider", ["amp"] = "Amp", ["goose"] = "Goose",
        ["kimi"] = "Kimi", ["crush"] = "Crush", ["cursor-agent"] = "Cursor Agent", ["qwen"] = "Qwen Code",
        ["acp"] = "ACP agent",
    };

    /// <summary>The agents that are a command on PATH, in the order the start page offers them.</summary>
    internal static IEnumerable<string> AgentCommands => AgentNames.Keys.Where(k => k != "acp");

    /// <summary>
    /// Titles an agent sets that name only itself — Claude Code's resting <c>Claude Code</c>, a product name — so
    /// they say nothing a name could use.
    /// </summary>
    private static readonly HashSet<string> ProductTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude", "claude code", "antigravity", "agy", "codex", "openai codex", "copilot", "github copilot", "gemini",
        "gemini cli", "opencode", "aider", "amp", "goose", "kimi", "crush", "cursor agent", "cursor-agent", "qwen",
        "qwen code", "new session", "new conversation",
    };

    /// <summary>Programs that ARE a shell, by the name the user knows each by.</summary>
    private static readonly Dictionary<string, string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bash"] = "bash", ["sh"] = "sh", ["zsh"] = "zsh", ["fish"] = "fish", ["dash"] = "dash", ["ksh"] = "ksh",
        ["tcsh"] = "tcsh", ["csh"] = "csh", ["nu"] = "nu", ["elvish"] = "elvish", ["xonsh"] = "xonsh",
        ["pwsh"] = "PowerShell", ["powershell"] = "PowerShell", ["cmd"] = "Command Prompt", ["login"] = "shell",
        ["wsl"] = "WSL", ["ssh"] = "ssh",
    };

    public static Result Resolve(Facts f)
    {
        var commandLine = f.CommandLine ?? CommandLine(f.Command, f.Args);
        var program = ProgramOf(f.Command);
        var agent = string.IsNullOrWhiteSpace(f.Agent) ? null : f.Agent.Trim().ToLowerInvariant();

        if (CleanGiven(f.Given, program, agent) is { } given) return new(Cap(given), SourceUser, commandLine);

        if (agent is not null)
        {
            if (CleanTitle(f.Title, program, agent) is { } title) return new(Cap(title), SourceTitle, commandLine);
            if (CleanTitle(f.RememberedTitle, program, agent) is { } remembered) return new(Cap(remembered), SourceTitle, commandLine);
            var where = Blank(f.Project) ?? Blank(f.Folder);
            var agentName = AgentName(agent);
            return new(Cap(where is null ? agentName : $"{agentName} · {where}"), SourceAgent, commandLine);
        }

        // A Windows shell on a WSL host says so and names the computer: "PowerShell" alone reads as the distro's own pwsh.
        if ((f.ShellTitle ?? WindowsShells.WindowsShellCommand.TitleOf(f.Command)) is { } windowsShell)
            return new(Cap(windowsShell), SourceShell, commandLine);
        if (program.Length > 0 && Shells.TryGetValue(program, out var shell) && (f.Args is null || f.Args.Count == 0 || IsLoginShellArgs(f.Args) || StaysOpen(program, f.Args)))
            return new(shell, SourceShell, commandLine);
        if (program.Length == 0) return new("shell", SourceShell, commandLine);
        return new(ShortCommand(program, f.Args), SourceCommand, commandLine);
    }

    /// <summary>The name a person calls an agent: <c>Claude</c> for <c>claude</c>; an unknown key is its own name.</summary>
    public static string AgentName(string agent) =>
        AgentNames.TryGetValue(agent.Trim(), out var name) ? name : agent.Trim();

    /// <summary>
    /// A title worth a name: decoration a program spins in front of it removed, and none at all when it only repeats
    /// the program, the agent or its product name, or is a path (a console's default title is its executable).
    /// </summary>
    public static string? CleanTitle(string? title, string program, string? agent)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        // A mailbox delivery notice the agent titled itself from is news about mail, not what the terminal is doing.
        if (MailboxPing.IsPingTitle(title)) return null;
        var t = title.Trim();
        var i = 0;
        while (i < t.Length && !char.IsLetterOrDigit(t[i]) && t[i] is not ('/' or '~' or '\\')) i++;
        t = t[i..].Trim();
        if (t.StartsWith("Administrator:", StringComparison.OrdinalIgnoreCase)) t = t["Administrator:".Length..].Trim();
        if (t.Length == 0) return null;
        if (t[0] is '/' or '~' || t.Length > 2 && char.IsLetter(t[0]) && t[1] == ':' && t[2] is '\\' or '/') return null;
        if (ProductTitles.Contains(t)) return null;
        if (program.Length > 0 && (string.Equals(t, program, StringComparison.OrdinalIgnoreCase) || ProgramOf(t) == program)) return null;
        if (agent is not null && (string.Equals(t, agent, StringComparison.OrdinalIgnoreCase) || string.Equals(t, AgentName(agent), StringComparison.OrdinalIgnoreCase)))
            return null;
        return t;
    }

    /// <summary>The program a command runs, lowercased, without directory or extension (<c>C:\x\Codex.exe</c> → <c>codex</c>).</summary>
    public static string ProgramOf(string? command) =>
        ActivityClassifier.ProgramName(command)?.ToLowerInvariant() ?? "";

    /// <summary>The command and its arguments as one line, arguments with spaces quoted.</summary>
    public static string CommandLine(string? command, IReadOnlyList<string>? args)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(command)) parts.Add(command.Trim());
        foreach (var a in args ?? []) parts.Add(a.Contains(' ') ? $"\"{a}\"" : a);
        return string.Join(' ', parts);
    }

    private static string ShortCommand(string program, IReadOnlyList<string>? args)
    {
        // Only as many arguments as the name can show: the line may be an agent's whole prompt.
        var shown = new List<string>();
        for (var (i, length) = (0, program.Length); i < (args?.Count ?? 0) && length <= MaxCommandChars; i++)
        {
            shown.Add(args![i]);
            length += args[i].Length + 1;
        }
        var line = CommandLine(program, shown);
        return line.Length <= MaxCommandChars ? line : line[..(MaxCommandChars - 1)].TrimEnd() + "…";
    }

    /// <summary>A shell started as a login or interactive shell (<c>bash -l</c>, <c>pwsh -NoLogo</c>) is still just the shell.</summary>
    private static bool IsLoginShellArgs(IReadOnlyList<string> args) =>
        args.All(a => a.StartsWith('-') && a.Length <= 16);

    /// <summary>A PowerShell that ran something first and stays open (<c>-NoExit</c>), or whose command is encoded: its line says nothing to a person.</summary>
    private static bool StaysOpen(string program, IReadOnlyList<string> args) =>
        program is "pwsh" or "powershell"
        // What stands after the script or the command is its own, not PowerShell's.
        && args.TakeWhile(a => !PowerShellOption(a, "-file", 2) && !PowerShellOption(a, "-command", 2)).Any(a => PowerShellOption(a, "-noexit", 4) || PowerShellOption(a, "-encodedcommand", 2) || a.Equals("-ec", StringComparison.OrdinalIgnoreCase));

    /// <summary>PowerShell takes an option by any beginning of its name that is long enough.</summary>
    private static bool PowerShellOption(string arg, string name, int least) =>
        arg.Length >= least && name.StartsWith(arg, StringComparison.OrdinalIgnoreCase);

    private static string? CleanGiven(string? given, string program, string? agent)
    {
        var g = given?.Trim();
        if (string.IsNullOrEmpty(g) || FallbackNames.Contains(g)) return null;
        // A pane named after the program it runs ("claude" on the pane claude runs in) names nothing.
        if (program.Length > 0 && string.Equals(g, program, StringComparison.OrdinalIgnoreCase)) return null;
        if (agent is not null && string.Equals(g, agent, StringComparison.OrdinalIgnoreCase)) return null;
        return g;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Cap(string s) => s.Length <= MaxNameChars ? s : s[..(MaxNameChars - 1)].TrimEnd() + "…";
}
