using System.Text;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using BashCommand = PsBash.Core.Parser.Ast.Command;

namespace BeagleTerm.SessionServer.CommandPolicy;

/// <summary>One program a command line runs, with its arguments.</summary>
/// <param name="Program">Its name without the folder, in small letters.</param>
/// <param name="Arguments">As the program gets them. What only the shell knows (a variable, the output of a command) is <see cref="CommandParts.Unknown"/> in them.</param>
/// <param name="RunsDownload">It runs as a program what another part of the line downloads.</param>
internal sealed record CommandPart(string Program, IReadOnlyList<string> Arguments, bool RunsDownload = false);

/// <summary>
/// The programs a Bash command line runs, each on its own: of chains, pipes, loops, functions, <c>$(...)</c>, and what
/// <c>bash -c</c>, <c>xargs</c>, <c>find -exec</c>, <c>timeout</c>, <c>ssh</c> and the like run in turn (docs/features/command-approval.md).
/// The line is read by the repo's Bash parser. A line that can't be read for certain has no parts: null, and the user is asked.
/// </summary>
internal sealed class CommandParts
{
    /// <summary>Stands in an argument for text only the shell knows.</summary>
    public const char Unknown = '\0';
    internal const int MaxChars = 64 * 1024;
    private const int MaxParts = 2000, MaxDepth = 8;

    /// <summary>What an <see cref="Unknown"/> is while the text around it is read again as a command line.</summary>
    private const string UnknownVariable = "${BEAGLE_UNKNOWN}";

    private static readonly HashSet<string> Shells = ["bash", "sh", "zsh", "dash", "ksh", "ash"];
    private static readonly HashSet<string> Interpreters = ["python", "python3", "node", "perl", "ruby", "php", "pwsh", "powershell"];
    private static readonly HashSet<string> Downloaders = ["curl", "wget", "fetch", "aria2c"];

    /// <summary>A program that runs the one named after its own options: those options that take a value, and how many words come before the program.</summary>
    private static readonly Dictionary<string, (string[] WithValue, int Before)> Runners = new(StringComparer.Ordinal)
    {
        ["env"] = (["-u", "--unset", "-C", "--chdir"], 0),
        ["command"] = ([], 0),
        ["builtin"] = ([], 0),
        ["exec"] = (["-a"], 0),
        ["time"] = (["-f", "-o"], 0),
        ["nohup"] = ([], 0),
        ["setsid"] = ([], 0),
        ["nice"] = (["-n"], 0),
        ["ionice"] = (["-c", "-n"], 0),
        ["stdbuf"] = (["-i", "-o", "-e"], 0),
        ["timeout"] = (["-k", "-s", "--kill-after", "--signal"], 1),
        ["sudo"] = (["-u", "--user", "-g", "--group", "-h", "--host", "-p", "--prompt", "-C", "-D", "-R", "-T", "-U"], 0),
        ["doas"] = (["-u", "-C"], 0),
        ["flock"] = (["-w", "--timeout", "-E", "--conflict-exit-code"], 1),
        ["busybox"] = ([], 0),
        ["watch"] = (["-n", "--interval"], 0),
        ["xargs"] = (["-a", "-d", "-E", "-I", "-L", "-n", "-P", "-s"], 0),
    };

    /// <summary>After <c>--</c> these have paths and patterns. Most others that take it run what follows: <c>npx</c>, <c>kubectl exec</c>, <c>tman run</c>.</summary>
    private static readonly HashSet<string> NamesAfterDashes =
        ["git", "gh", "grep", "egrep", "fgrep", "rg", "ag", "rm", "mv", "cp", "ln", "ls", "cat", "sed", "awk", "head", "tail", "mkdir", "touch", "chmod", "chown", "tar", "echo", "printf", "cd", "set", "test"];

    private static readonly HashSet<char> SshWithValue = [.. "BbcDEeFIiJLlmOopQRSWw"];

    private readonly record struct Word(string Text, bool Downloaded);

    private sealed class UnreadableException : Exception;

    private readonly List<CommandPart> _parts = [];
    private int _depth;

    private CommandParts() { }

    /// <summary>What <paramref name="line"/> runs, or null when that is not certain.</summary>
    public static IReadOnlyList<CommandPart>? Of(string line)
    {
        if (line.Length > MaxChars || line.Contains(Unknown)) return null;
        var parts = new CommandParts();
        try { parts.Script(line, downloadIn: false); }
        // The parser says what it can't read by throwing; whatever it was, nothing is known of the line.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        return parts._parts;
    }

    private void Script(string text, bool downloadIn)
    {
        if (++_depth > MaxDepth) throw new UnreadableException();
        if (BashParser.Parse(text.Replace(Unknown.ToString(), UnknownVariable, StringComparison.Ordinal)) is { } command) Walk(command, downloadIn);
        _depth--;
    }

    /// <param name="downloadIn">What the command reads was downloaded earlier in its pipe.</param>
    private void Walk(BashNode node, bool downloadIn)
    {
        switch (node)
        {
            case BashCommand.Simple c:
                Simple(c, downloadIn);
                break;
            case BashCommand.Pipeline c:
                foreach (var one in c.Commands)
                {
                    var before = _parts.Count;
                    Walk(one, downloadIn);
                    downloadIn |= Downloads(before);
                }
                break;
            case BashCommand.AndOrList c: foreach (var one in c.Commands) Walk(one, downloadIn); break;
            case BashCommand.CommandList c: foreach (var one in c.Commands) Walk(one, downloadIn); break;
            case BashCommand.Background c: Walk(c.Inner, downloadIn); break;
            case BashCommand.Subshell c: Walk(c.Body, downloadIn); Redirects(c.Redirects); break;
            case BashCommand.BraceGroup c: Walk(c.Body, downloadIn); Redirects(c.Redirects); break;
            case BashCommand.ShFunction c: Walk(c.Body, downloadIn); break;
            case BashCommand.If c:
                foreach (var arm in c.Arms) { Walk(arm.Cond, downloadIn); Walk(arm.Body, downloadIn); }
                if (c.ElseBody is { } other) Walk(other, downloadIn);
                Redirects(c.Redirects);
                break;
            case BashCommand.While c: Walk(c.Cond, downloadIn); Walk(c.Body, downloadIn); Redirects(c.Redirects); break;
            case BashCommand.ForIn c: Words(c.List); Walk(c.Body, downloadIn); Redirects(c.Redirects); break;
            case BashCommand.Select c: Words(c.List); Walk(c.Body, downloadIn); Redirects(c.Redirects); break;
            case BashCommand.ForArith c:
                foreach (var part in new[] { c.Init, c.Cond, c.Step }) if (part is not null) RunsNothing(part.Source);
                Walk(c.Body, downloadIn);
                Redirects(c.Redirects);
                break;
            case BashCommand.Case c:
                Read(c.Expr);
                foreach (var arm in c.Arms)
                {
                    foreach (var pattern in arm.Patterns) RunsNothing(pattern);
                    Walk(arm.Body, downloadIn);
                }
                Redirects(c.Redirects);
                break;
            case BashCommand.BoolExpr c: Words(c.Inner); break;
            case BashCommand.ArithCommand c: RunsNothing(c.Expr.Source); break;
            case BashCommand.ShAssignment c:
                Assignments(c.Pairs);
                if (!c.TempPrefix.IsDefault) Assignments(c.TempPrefix);
                Redirects(c.Redirects);
                break;
            // A kind of command a later parser knows and this does not.
            default: throw new UnreadableException();
        }
    }

    private bool Downloads(int from) => _parts.Skip(from).Any(p => Downloaders.Contains(p.Program));

    private void Assignments(IEnumerable<Assignment> pairs)
    {
        foreach (var pair in pairs)
        {
            if (pair.Value is { } value) Read(value);
            if (pair.ArrayValue is { } array) Words(array.Elements);
        }
    }

    private void Simple(BashCommand.Simple c, bool downloadIn)
    {
        foreach (var pair in c.EnvPairs) if (pair.Value is { } value) Read(value);
        var words = Words(c.Words);
        var given = new List<string>();
        void Here(HereDoc doc)
        {
            if (doc.Word is { } word) given.Add(Read(word).Text);
            else
            {
                if (doc.Expand) RunsNothing(doc.Body);
                given.Add(doc.Body);
            }
        }
        if (!c.HereDocs.IsDefaultOrEmpty) foreach (var doc in c.HereDocs) Here(doc);
        if (!c.Redirects.IsDefaultOrEmpty)
            foreach (var redirect in c.Redirects)
            {
                if (redirect.Here is { } doc) Here(doc);
                else if (Read(redirect.Target).Downloaded && redirect.Op == "<") downloadIn = true;
            }
        if (words.Count > 0) Run(words, downloadIn, given);
    }

    /// <summary>One program with its arguments, and what that runs in turn.</summary>
    /// <param name="given">The text it is given to read on the line itself.</param>
    private void Run(IReadOnlyList<Word> words, bool downloadIn, IReadOnlyList<string> given)
    {
        var program = NameOf(words[0].Text);
        var arguments = words.Skip(1).ToList();
        var texts = arguments.Select(a => a.Text).ToArray();
        void Add(bool runsDownload = false)
        {
            if (_parts.Count >= MaxParts) throw new UnreadableException();
            _parts.Add(new CommandPart(program, texts, runsDownload));
        }

        if (Shells.Contains(program))
        {
            var (script, file, asked) = ShellArguments(arguments);
            // A question such as --version reads nothing.
            Add(asked ? false : script?.Downloaded ?? file?.Downloaded ?? (downloadIn && given.Count == 0));
            if (script is { Downloaded: false } text) Script(text.Text, downloadIn);
            else if (script is null && file is null && !asked) foreach (var part in given) Script(part, downloadIn: false);
            return;
        }
        if (Interpreters.Contains(program))
        {
            var operand = arguments.FirstOrDefault(a => a.Text is "-" || !a.Text.StartsWith('-'));
            // With -c, -e, -m or a file the download is only what it reads.
            Add(operand.Downloaded || downloadIn && given.Count == 0 && texts.All(t => t == "-"));
            return;
        }
        if (program is "source" or ".")
        {
            Add(arguments.Any(a => a.Downloaded));
            return;
        }
        if (program == "eval")
        {
            var downloaded = arguments.Any(a => a.Downloaded);
            Add(downloaded);
            if (!downloaded) Script(string.Join(' ', texts), downloadIn);
            return;
        }
        Add();
        if (program == "trap")
        {
            if (arguments.FirstOrDefault(a => a.Text != "--") is { Text: { Length: > 0 } text } && !text.StartsWith('-')) Script(text, downloadIn: false);
        }
        else if (program == "ssh")
        {
            var at = 0;
            while (at < texts.Length && texts[at].StartsWith('-')) at += texts[at].Length == 2 && SshWithValue.Contains(texts[at][1]) ? 2 : 1;
            // After the host: what the other computer's shell is given.
            if (at + 1 < texts.Length) Remote(string.Join(' ', texts.Skip(at + 1)), downloadIn, given);
            else if (at < texts.Length) foreach (var part in given) Script(part, downloadIn: false);
        }
        else if (program is "find" or "fd" or "fdfind")
        {
            for (var at = 0; at < texts.Length; at++)
            {
                if (texts[at] is not ("-exec" or "-execdir" or "-ok" or "-okdir" or "-x" or "-X" or "--exec" or "--exec-batch")) continue;
                var end = at + 1;
                while (end < texts.Length && texts[end] != ";" && !(texts[end] == "+" && texts[end - 1] == "{}")) end++;
                if (end > at + 1) Run(arguments[(at + 1)..end], downloadIn: false, []);
                at = end;
            }
        }
        else if (Runners.TryGetValue(program, out var runner) && !(program == "command" && texts.Length > 0 && texts[0] is "-v" or "-V"))
        {
            var at = 0;
            while (at < texts.Length && texts[at].Length > 1 && texts[at][0] == '-')
            {
                if (program == "env" && (texts[at].StartsWith("-S", StringComparison.Ordinal) || texts[at].StartsWith("--split-string", StringComparison.Ordinal))) throw new UnreadableException();
                if (texts[at] == "--") { at++; break; }
                at += runner.WithValue.Contains(texts[at]) ? 2 : 1;
            }
            at += runner.Before;
            while (program is "env" or "sudo" && at < texts.Length && texts[at].IndexOf('=') > 0) at++;
            // xargs keeps what it reads for the arguments; the program it starts reads nothing.
            if (at < texts.Length) Run(arguments[at..], downloadIn && program != "xargs", program == "xargs" ? [] : given);
        }
        else if (!NamesAfterDashes.Contains(program) && Array.IndexOf(texts, "--") is >= 0 and var dashes && dashes + 1 < texts.Length)
            Handed(arguments[(dashes + 1)..]);
    }

    /// <summary>What a program is given after <c>--</c>: a command, or a line for a shell. Options are for the program itself.</summary>
    private void Handed(List<Word> words)
    {
        if (words[0].Text.StartsWith('-')) return;
        if (words[0].Text.Contains(' ')) Script(string.Join(' ', words.Select(w => w.Text)), downloadIn: false);
        else Run(words, downloadIn: false, []);
    }

    /// <summary>A line for the shell of another computer, which reads what ssh is given.</summary>
    private void Remote(string line, bool downloadIn, IReadOnlyList<string> given)
    {
        var before = _parts.Count;
        Script(line, downloadIn);
        // "ssh box bash -s" with a here-document: the shell over there runs it.
        if (_parts.Skip(before).Any(p => Shells.Contains(p.Program) && p.Arguments.All(a => a.StartsWith('-') && !IsScriptOption(a))))
            foreach (var part in given) Script(part, downloadIn: false);
    }

    private static bool IsScriptOption(string option) => option.Length > 1 && option[1] != '-' && option.Contains('c');

    private static (Word? Script, Word? File, bool Asked) ShellArguments(List<Word> arguments)
    {
        for (var at = 0; at < arguments.Count; at++)
        {
            var text = arguments[at].Text;
            if (text is "--version" or "--help") return (null, null, true);
            if (text is "-" or "--") return at + 1 < arguments.Count ? (null, arguments[at + 1], false) : (null, null, false);
            if (text.Length > 1 && text[0] is '-' or '+')
            {
                if (text[0] == '-' && IsScriptOption(text))
                {
                    var script = at + 1;
                    while (script < arguments.Count && arguments[script].Text.StartsWith('-')) script++;
                    return script < arguments.Count ? (arguments[script], null, false) : throw new UnreadableException();
                }
                // What follows -s are the script's arguments: the script itself is read.
                if (text[0] == '-' && text[1] != '-' && text.Contains('s')) return (null, null, false);
                if (text is "-o" or "+o" or "-O" or "+O" or "--rcfile" or "--init-file") at++;
                continue;
            }
            return (null, arguments[at], false);
        }
        return (null, null, false);
    }

    /// <summary>The program a word names: its last part, which must be known.</summary>
    private static string NameOf(string word)
    {
        var name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..].ToLowerInvariant();
        if (name.Length == 0 || name[0] == '-' || name.Contains(Unknown)) throw new UnreadableException();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    // --- words ---------------------------------------------------------------------------------------------------------

    private List<Word> Words(IEnumerable<CompoundWord> words) => [.. words.Select(Read)];

    private void Redirects(System.Collections.Immutable.ImmutableArray<Redirect> redirects)
    {
        if (redirects.IsDefaultOrEmpty) return;
        foreach (var redirect in redirects)
        {
            Read(redirect.Target);
            if (redirect.Here is { Word: null, Expand: true } doc) RunsNothing(doc.Body);
            else if (redirect.Here is { Word: { } word }) Read(word);
        }
    }

    /// <summary>The text of a word. What it runs to get it is added to the parts.</summary>
    private Word Read(CompoundWord word)
    {
        var text = new StringBuilder();
        var downloaded = false;
        foreach (var part in word.Parts) Read(part, text, ref downloaded);
        return new Word(text.ToString(), downloaded);
    }

    private void Read(WordPart part, StringBuilder text, ref bool downloaded)
    {
        switch (part)
        {
            case WordPart.Literal p: text.Append(p.Value); break;
            case WordPart.EscapedLiteral p: text.Append(p.Value); break;
            case WordPart.SingleQuoted p: text.Append(p.Value); break;
            case WordPart.AnsiCQuoted p: text.Append(p.Value.Contains('\\') ? Unknown.ToString() : p.Value); break;
            case WordPart.DoubleQuoted p: foreach (var inner in p.Parts) Read(inner, text, ref downloaded); break;
            case WordPart.GlobPart p: text.Append(p.Pattern); break;
            case WordPart.TildeSub p: text.Append('~').Append(p.User).Append(p.SlashConsumed ? "/" : ""); break;
            case WordPart.SimpleVarSub: text.Append(Unknown); break;
            case WordPart.BracedVarSub p:
                if (p.ArgWord is { } argument) foreach (var inner in argument) Read(inner, new StringBuilder(), ref downloaded);
                else RunsNothing(p.Suffix);
                text.Append(Unknown);
                break;
            case WordPart.ArithSub p: RunsNothing(p.Expr.Source); text.Append(Unknown); break;
            case WordPart.BracedTuple p: foreach (var item in p.Items) RunsNothing(item); text.Append(Unknown); break;
            case WordPart.BracedRange: text.Append(Unknown); break;
            case WordPart.CommandSub p: downloaded |= Inner(p.Body); text.Append(Unknown); break;
            case WordPart.ProcessSub p: downloaded |= Inner(p.Body) && p.IsInput; text.Append(Unknown); break;
            default: throw new UnreadableException();
        }
    }

    private bool Inner(BashNode body)
    {
        var before = _parts.Count;
        Walk(body, downloadIn: false);
        return Downloads(before);
    }

    /// <summary>Text the parser left as it was written: with a command in it, nothing is known of the line.</summary>
    private static void RunsNothing(string? text)
    {
        if (text is not null && (text.Contains("$(", StringComparison.Ordinal) || text.Contains('`'))) throw new UnreadableException();
    }
}
