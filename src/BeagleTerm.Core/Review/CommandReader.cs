using System.Text;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using BashCommand = PsBash.Core.Parser.Ast.Command;

namespace BeagleTerm.Review;

/// <summary>One simple command of a line: its words with the quoting removed, and what joined it to the one before.</summary>
internal sealed record CommandStep(
    IReadOnlyList<string> Argv, IReadOnlyList<(string Name, string Value)> Env,
    IReadOnlyList<(string Op, string Target)> Redirects, string JoinedBy);

/// <summary>A line read completely, or why it was not.</summary>
internal sealed record CommandReading(IReadOnlyList<CommandStep>? Steps, string? Why)
{
    public static CommandReading Unreadable(string why) => new(null, why);
}

/// <summary>
/// Reads a command line into simple commands with literal words, or refuses. It never guesses: a substitution, a
/// variable, a wildcard, a function, a loop, a background job, a here-document, an unusual character — anything whose
/// meaning depends on more than the text — is "cannot be read", and the user is asked.
///
/// <para>
/// A POSIX line is read TWICE, by the repo's bash parser (<see cref="BashParser"/>) and by a small strict scanner, and
/// both must find the same words. Reading it differently from the shell that runs it is the one mistake a filter like
/// this cannot afford, and two readers that disagree are the sign of it.
/// </para>
/// <para>
/// A Windows line may be run by PowerShell, by cmd or by Git Bash, and the request does not say which. So only text
/// that means the same in all of them is read: plain words, simple double quotes, and <c>&amp;&amp;</c>.
/// </para>
/// </summary>
internal static class CommandReader
{
    internal const int MaxLineChars = 4000;
    private const int MaxSteps = 20;

    public static CommandReading Read(string line, ReviewShell shell)
    {
        if (string.IsNullOrWhiteSpace(line)) return CommandReading.Unreadable("the command is empty");
        if (line.Length > MaxLineChars) return CommandReading.Unreadable("the command is too long to check");
        line = line.Trim();
        foreach (var ch in line)
        {
            // Look-alikes, zero-width and bidirectional characters make a line read differently from how it runs.
            if (ch == '\n') continue;
            if (ch > 0x7e || ch < 0x20) return CommandReading.Unreadable("the command has unusual characters in it");
        }
        return shell == ReviewShell.Windows ? ReadWindows(line) : ReadPosix(line);
    }

    // --- POSIX ---------------------------------------------------------------------------------------------------------

    private static CommandReading ReadPosix(string line)
    {
        var scanned = Scan(line);
        if (scanned.Steps is not { } steps) return scanned;
        var parsed = new List<(List<string> Words, List<string> Env, List<string> Targets)>();
        try
        {
            if (BashParser.Parse(line) is not { } root || !Flatten(root, parsed))
                return CommandReading.Unreadable("the command uses shell features BeagleTerm does not check");
        }
        catch (Exception) { return CommandReading.Unreadable("the command could not be parsed"); }
        var agree = parsed.Count == steps.Count;
        for (var i = 0; agree && i < steps.Count; i++)
            agree = parsed[i].Words.SequenceEqual(steps[i].Argv, StringComparer.Ordinal)
                && parsed[i].Env.SequenceEqual(steps[i].Env.Select(e => e.Value), StringComparer.Ordinal)
                && parsed[i].Targets.SequenceEqual(steps[i].Redirects.Select(r => r.Target), StringComparer.Ordinal);
        return agree ? scanned : CommandReading.Unreadable("the command could be read in more than one way");
    }

    private static bool Flatten(BashCommand command, List<(List<string>, List<string>, List<string>)> into)
    {
        switch (command)
        {
            case BashCommand.Simple s:
            {
                if (!s.HereDocs.IsDefaultOrEmpty) return false;
                List<string> words = [], env = [], targets = [];
                foreach (var w in s.Words) { if (Literal(w) is not { } t) return false; words.Add(t); }
                foreach (var e in s.EnvPairs)
                {
                    if (e.Value is null) { env.Add(""); continue; }
                    if (Literal(e.Value) is not { } v) return false;
                    env.Add(v);
                }
                if (!s.Redirects.IsDefaultOrEmpty)
                    foreach (var r in s.Redirects)
                    {
                        if (r.Here is not null || r.FdVar is not null || r.ReadWrite || Literal(r.Target) is not { } t) return false;
                        targets.Add(t);
                    }
                into.Add((words, env, targets));
                return true;
            }
            case BashCommand.Pipeline { Negated: false, Time: PipelineTime.None } p:
                return p.Commands.All(c => Flatten(c, into));
            case BashCommand.AndOrList a:
                return a.Commands.All(c => Flatten(c, into));
            case BashCommand.CommandList l:
                return l.Commands.All(c => Flatten(c, into));
            default:
                return false;
        }
    }

    private static string? Literal(CompoundWord word)
    {
        var sb = new StringBuilder();
        foreach (var part in word.Parts)
            if (!Append(part, sb)) return null;
        return sb.ToString();
    }

    private static bool Append(WordPart part, StringBuilder sb)
    {
        switch (part)
        {
            case WordPart.Literal l: sb.Append(l.Value); return true;
            case WordPart.EscapedLiteral e: sb.Append(e.Value); return true;
            case WordPart.SingleQuoted q: sb.Append(q.Value); return true;
            case WordPart.DoubleQuoted d: return d.Parts.All(p => Append(p, sb));
            default: return false;
        }
    }

    private static CommandReading Scan(string line)
    {
        var steps = new List<CommandStep>();
        List<string> argv = [];
        List<(string, string)> env = [];
        List<(string, string)> redirects = [];
        string joined = "", pendingRedirect = "";
        var i = 0;

        bool End(string op, out string? why)
        {
            why = null;
            if (pendingRedirect.Length > 0) { why = "the command is incomplete"; return false; }
            if (argv.Count == 0)
            {
                why = env.Count > 0 ? "the command only sets variables" : "the command is incomplete";
                return false;
            }
            steps.Add(new CommandStep(argv, env, redirects, joined));
            argv = []; env = []; redirects = []; joined = op;
            if (steps.Count > MaxSteps) { why = "the command has too many parts to check"; return false; }
            return true;
        }

        while (i < line.Length)
        {
            var c = line[i];
            if (c == ' ') { i++; continue; }
            if (c == '\n' || c == ';')
            {
                if (c == ';' && i + 1 < line.Length && line[i + 1] == ';') return CommandReading.Unreadable("the command uses shell features BeagleTerm does not check");
                i++;
                if (i >= line.Length) break;                                    // a trailing separator
                if (c == '\n' && argv.Count == 0 && env.Count == 0) continue;    // a blank line
                if (!End(";", out var why)) return CommandReading.Unreadable(why!);
                continue;
            }
            if (c is '&' or '|')
            {
                var two = i + 1 < line.Length ? line.Substring(i, 2) : "";
                if (two is "&&" or "||") { i += 2; if (!End(two, out var why)) return CommandReading.Unreadable(why!); continue; }
                if (c == '|' && two != "|&") { i++; if (!End("|", out var why)) return CommandReading.Unreadable(why!); continue; }
                if (two is "&>") return CommandReading.Unreadable("the command redirects in a way BeagleTerm does not check");
                return CommandReading.Unreadable("the command runs something in the background");
            }

            // A redirection, with an optional file descriptor in front of it.
            var r = i;
            while (r < line.Length && char.IsAsciiDigit(line[r])) r++;
            if (r < line.Length && line[r] is '<' or '>' && pendingRedirect.Length == 0)
            {
                var rest = line[r..];
                if (rest.StartsWith("<<", StringComparison.Ordinal) || rest.StartsWith("<(", StringComparison.Ordinal)
                    || rest.StartsWith(">(", StringComparison.Ordinal) || rest.StartsWith("<>", StringComparison.Ordinal) || rest.StartsWith("<&", StringComparison.Ordinal))
                    return CommandReading.Unreadable("the command feeds in text BeagleTerm does not check");
                var op = rest.StartsWith(">&", StringComparison.Ordinal) ? ">&" : rest.StartsWith(">>", StringComparison.Ordinal) ? ">>"
                    : rest.StartsWith(">|", StringComparison.Ordinal) ? ">|" : rest[..1];
                pendingRedirect = op;
                i = r + op.Length;
                continue;
            }

            var (word, bare, next, problem) = Word(line, i);
            if (problem is not null) return CommandReading.Unreadable(problem);
            i = next;
            if (pendingRedirect.Length > 0) { redirects.Add((pendingRedirect, word)); pendingRedirect = ""; continue; }
            if (argv.Count == 0 && bare.IndexOf('=') is > 0 and var eq && IsName(bare[..eq]))
            {
                env.Add((word[..eq], word[(eq + 1)..]));
                continue;
            }
            argv.Add(word);
        }
        if (argv.Count > 0 || env.Count > 0 || pendingRedirect.Length > 0)
        {
            if (!End("", out var why)) return CommandReading.Unreadable(why!);
        }
        else if (joined is "&&" or "||" or "|") return CommandReading.Unreadable("the command is incomplete");
        return steps.Count > 0 ? new CommandReading(steps, null) : CommandReading.Unreadable("the command is empty");
    }

    private static bool IsName(string s) =>
        s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] == '_') && s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    /// <summary>One word from <paramref name="i"/>: its value, its unquoted prefix (for NAME=), and where it ends.</summary>
    private static (string Word, string Bare, int Next, string? Problem) Word(string line, int i)
    {
        var sb = new StringBuilder();
        var bare = new StringBuilder();
        var quotedYet = false;
        var start = i;
        while (i < line.Length)
        {
            var c = line[i];
            if (c is ' ' or '\n' or ';' or '&' or '|' or '<' or '>') break;
            switch (c)
            {
                case '\'':
                {
                    quotedYet = true;
                    var end = line.IndexOf('\'', i + 1);
                    if (end < 0) return ("", "", i, "the command has an unfinished quote");
                    sb.Append(line, i + 1, end - i - 1);
                    i = end + 1;
                    continue;
                }
                case '"':
                {
                    quotedYet = true;
                    i++;
                    for (; ; i++)
                    {
                        if (i >= line.Length) return ("", "", i, "the command has an unfinished quote");
                        var q = line[i];
                        if (q == '"') { i++; break; }
                        if (q == '`') return ("", "", i, "the command runs another command inside it");
                        if (q == '$') return ("", "", i, Dollar(line, i));
                        if (q == '\\')
                        {
                            if (i + 1 >= line.Length) return ("", "", i, "the command has an unfinished quote");
                            var n = line[i + 1];
                            if (n == '\n') return ("", "", i, "the command is split in a way BeagleTerm does not check");
                            if (n is '"' or '\\' or '$' or '`') { sb.Append(n); i++; continue; }
                        }
                        sb.Append(q);
                    }
                    continue;
                }
                case '\\':
                    quotedYet = true;
                    if (i + 1 >= line.Length || line[i + 1] == '\n') return ("", "", i, "the command is split in a way BeagleTerm does not check");
                    sb.Append(line[i + 1]);
                    i += 2;
                    continue;
                case '`': return ("", "", i, "the command runs another command inside it");
                case '$': return ("", "", i, Dollar(line, i));
                case '*' or '?' or '[' or ']': return ("", "", i, "the command uses a wildcard, so which files it touches is not in the text");
                case '(' or ')' or '{' or '}': return ("", "", i, "the command uses shell features BeagleTerm does not check");
                case '~' when i == start || line[i - 1] is '=' or ':': return ("", "", i, "the command names a path in your home folder");
                case '#' when i == start: return ("", "", i, "the command has a comment in it");
                case '!' when i == start: return ("", "", i, "the command uses shell features BeagleTerm does not check");
            }
            sb.Append(c);
            if (!quotedYet) bare.Append(c);
            i++;
        }
        return (sb.ToString(), bare.ToString(), i, null);
    }

    private static string Dollar(string line, int i) =>
        i + 1 < line.Length && line[i + 1] == '(' ? "the command runs another command inside it"
        : i + 1 < line.Length && line[i + 1] is '\'' or '"' ? "the command uses coded text"
        : "the command depends on a variable BeagleTerm cannot see";

    // --- Windows ------------------------------------------------------------------------------------------------------

    private static CommandReading ReadWindows(string line)
    {
        var steps = new List<CommandStep>();
        List<string> argv = [];
        var joined = "";
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if (c == ' ') { i++; continue; }
            if (c == '&' && i + 1 < line.Length && line[i + 1] == '&')
            {
                if (argv.Count == 0) return CommandReading.Unreadable("the command is incomplete");
                steps.Add(new CommandStep(argv, [], [], joined));
                argv = []; joined = "&&"; i += 2;
                if (steps.Count > MaxSteps) return CommandReading.Unreadable("the command has too many parts to check");
                continue;
            }
            var sb = new StringBuilder();
            if (c == '"')
            {
                var end = line.IndexOf('"', i + 1);
                if (end < 0) return CommandReading.Unreadable("the command has an unfinished quote");
                var inner = line[(i + 1)..end];
                // A backslash before the closing quote escapes it for some programs and not for others.
                if (inner.EndsWith('\\') || !inner.All(ch => ch == ' ' || Plain(ch))) return CommandReading.Unreadable(WindowsWhy(inner));
                sb.Append(inner);
                i = end + 1;
                if (i < line.Length && line[i] != ' ') return CommandReading.Unreadable("the command is quoted in a way BeagleTerm does not check");
            }
            else
            {
                while (i < line.Length && line[i] != ' ')
                {
                    if (!Plain(line[i]) || (line[i] == '@' && sb.Length == 0)) return CommandReading.Unreadable(WindowsWhy(line[i..]));
                    sb.Append(line[i++]);
                }
            }
            argv.Add(sb.ToString());
        }
        if (argv.Count == 0) return CommandReading.Unreadable("the command is incomplete");
        steps.Add(new CommandStep(argv, [], [], joined));
        return new CommandReading(steps, null);
    }

    private static bool Plain(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '/' or '\\' or ':' or '=' or '+' or '-' or '@' or '~';

    private static string WindowsWhy(string at) => at.Length == 0 ? "the command is quoted in a way BeagleTerm does not check" : at[0] switch
    {
        '%' or '$' => "the command depends on a variable BeagleTerm cannot see",
        '*' or '?' => "the command uses a wildcard, so which files it touches is not in the text",
        '|' or '>' or '<' or ';' or '&' => "the command is chained or redirected in a way BeagleTerm does not check on Windows",
        '^' or '`' => "the command uses coded text",
        _ => "the command uses shell features BeagleTerm does not check on Windows",
    };
}
