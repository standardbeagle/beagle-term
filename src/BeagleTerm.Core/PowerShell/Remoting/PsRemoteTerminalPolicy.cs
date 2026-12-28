using System.Management.Automation.Language;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>
/// What a PowerShell remoting session cannot run, and the words it refuses them with. The one
/// owner of that decision: the daemon asks it before a command reaches the remote runspace and
/// before it would open a terminal for such a session.
///
/// <para>
/// PSRP carries objects and text; it has no terminal. A full-screen or interactive program run
/// through it either hangs waiting for keystrokes that can never arrive, or — on the terminal
/// path a local session takes — would start on THIS computer instead of the remote one. Such a program
/// gets a terminal there where one is possible (<see cref="TerminalArgvFor"/>); else a clear refusal says
/// why, and names an SSH session to the same host as the way to run it.
/// Non-interactive native commands (<c>ipconfig</c>, <c>git status</c>, <c>hostname</c>) run in the
/// remote runspace and come back as text.
/// </para>
/// <para>
/// The list is of programs that are interactive by nature. It cannot be complete — any program can
/// wait on stdin — so a command missing from it runs, and Ctrl+C (which stops the remote pipeline)
/// is the way out of one that turns out to wait.
/// </para>
/// </summary>
public static class PsRemoteTerminalPolicy
{
    private static readonly HashSet<string> InteractivePrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        // Editors and pagers
        "vim", "vi", "nvim", "view", "nano", "pico", "emacs", "micro", "joe", "ed", "edit", "notepad",
        "less", "more", "most", "man",
        // Full-screen monitors and multiplexers
        "htop", "top", "btop", "atop", "glances", "watch", "tmux", "screen", "mc", "ranger", "nnn",
        // Interactive clients and agents
        "ssh", "telnet", "ftp", "sftp", "mysql", "psql", "sqlite3", "mongo", "mongosh", "redis-cli",
        "python", "python3", "ipython", "node", "irb", "ghci", "claude", "copilot", "gemini", "codex",
        // A bare shell is a REPL
        "bash", "sh", "zsh", "fish", "cmd", "powershell", "pwsh", "wsl",
    };

    /// <summary>
    /// The refusal for <paramref name="command"/> in a remoting session to
    /// <paramref name="hostLabel"/>, or null when it may run there.
    /// </summary>
    /// <param name="explicitTerminal">
    /// The caller asked for a terminal outright (<c>/x</c>, <c>/tile</c>, a spawn): refused whatever
    /// the program is.
    /// </param>
    /// <param name="block">What on the host itself rules a terminal out, so the refusal can say so.</param>
    public static string? RefusalFor(string? command, string hostLabel, bool explicitTerminal = false,
        PsRemoteTerminalBlock? block = null)
    {
        var trimmed = command?.Trim() ?? "";
        if (explicitTerminal)
            return Refusal(FirstWord(trimmed) is { Length: > 0 } p ? $"'{p}'" : "This", hostLabel, block,
                "BeagleTerm can't open one there for this.");
        if (trimmed.Length == 0) return null;

        var program = FirstWord(trimmed);
        if (program.Length == 0) return null;
        // The REMOTE host's path, whichever separator it uses — not this daemon's Path rules.
        var bare = program.Trim('"', '\'', '&', ' ');
        bare = bare[(bare.LastIndexOfAny(['/', '\\']) + 1)..];
        var name = Path.GetFileNameWithoutExtension(bare);
        if (!InteractivePrograms.Contains(name)) return null;

        // A one-shot run of an interpreter or shell is not interactive: `python -c "…"`,
        // `bash -c "…"`, `cmd /c …`, `node script.js`, `sqlite3 db "select …"`.
        var args = trimmed[program.Length..].Trim();
        if (args.Length > 0 && IsOneShot(name, args)) return null;
        return Refusal($"'{name}'", hostLabel, block,
            "BeagleTerm opens one there when the program stands alone on the line, without a variable, a pipeline or a redirection.");
    }

    /// <summary>
    /// The program and arguments a terminal on the host is to start for <paramref name="command"/>, or null when the line runs in
    /// the session: it needs no terminal, or it is more than one program with words to be taken as they stand. A terminal starts a
    /// program without a shell, so a variable, a pipeline or a redirection would reach it as text.
    /// </summary>
    public static string[]? TerminalArgvFor(string command)
    {
        if (RefusalFor(command, "") is null) return null;
        var line = Parser.ParseInput(command.Trim(), out _, out var errors);
        if (errors.Length > 0 || line.ParamBlock is not null || line.BeginBlock is not null || line.ProcessBlock is not null
            || line.EndBlock?.Statements is not [PipelineAst { Background: false, PipelineElements: [CommandAst { Redirections.Count: 0, InvocationOperator: TokenKind.Unknown } only] }])
            return null;
        var words = new List<string>();
        foreach (var element in only.CommandElements)
        {
            switch (element)
            {
                case StringConstantExpressionAst word: words.Add(word.Value); break;
                case ConstantExpressionAst or CommandParameterAst { Argument: null or StringConstantExpressionAst or ConstantExpressionAst }: words.Add(element.Extent.Text); break;
                default: return null;
            }
        }
        return [.. words];
    }

    private static bool IsOneShot(string name, string args)
    {
        switch (name.ToLowerInvariant())
        {
            case "python": case "python3": case "node": case "irb": case "ghci":
            case "bash": case "sh": case "zsh": case "fish": case "pwsh": case "powershell":
            case "cmd": case "wsl":
            case "mysql": case "psql": case "sqlite3": case "redis-cli": case "mongosh": case "mongo":
                // With arguments these run a script, a -c/-e/-Command line, or a query, and exit —
                // except an explicit request for interactivity.
                return !args.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(a => a is "-i" or "--interactive" or "-NoExit" or "-noexit" or "/k" or "/K");
            case "man": case "less": case "more": case "most":
                return false;
            default:
                return false;
        }
    }

    private static string FirstWord(string text)
    {
        if (text.Length == 0) return "";
        if (text[0] is '"' or '\'')
        {
            var close = text.IndexOf(text[0], 1);
            return close > 0 ? text[..(close + 1)] : text;
        }
        var end = text.IndexOfAny([' ', '\t', '|', ';']);
        return end < 0 ? text : text[..end];
    }

    /// <param name="possible">Said when nothing on the host rules a terminal out: what BeagleTerm does there.</param>
    private static string Refusal(string what, string hostLabel, PsRemoteTerminalBlock? block, string possible) =>
        $"{what} needs a terminal, and commands in a PowerShell remoting session to {hostLabel} run without one. " +
        (block?.Sentence ?? possible) +
        $" An SSH session to the same host (workspace://{hostLabel}) has a terminal.";
}
