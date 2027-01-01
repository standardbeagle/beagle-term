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
    private const int MaxParts = 2000, MaxDepth = 8, MaxArithmetic = 16, MaxSubstitutions = 400;

    /// <summary>What an <see cref="Unknown"/> is while the text around it is read again as a command line.</summary>
    private const string UnknownVariable = "${BEAGLE_UNKNOWN}";

    private static readonly HashSet<string> Shells = ["bash", "sh", "zsh", "dash", "ksh", "ash"];
    private static readonly HashSet<string> Interpreters = ["python", "node", "perl", "ruby", "php", "pwsh", "powershell"];
    private static readonly HashSet<string> Downloaders = ["curl", "wget", "fetch", "aria2c"];

    /// <summary>A program that runs the one named after its own options: those options that take a value, and how many words come before the program.</summary>
    private static readonly Dictionary<string, (string[] WithValue, int Before)> Runners = new(StringComparer.Ordinal)
    {
        ["env"] = (["-u", "--unset", "-C", "--chdir"], 0),
        ["command"] = ([], 0),
        ["builtin"] = ([], 0),
        ["exec"] = (["-a"], 0),
        ["time"] = (["-f", "-o", "--format", "--output"], 0),
        ["nohup"] = ([], 0),
        ["setsid"] = ([], 0),
        ["nice"] = (["-n", "--adjustment"], 0),
        ["ionice"] = (["-c", "-n", "--class", "--classdata"], 0),
        ["stdbuf"] = (["-i", "-o", "-e", "--input", "--output", "--error"], 0),
        ["timeout"] = (["-k", "-s", "--kill-after", "--signal"], 1),
        ["sudo"] = (["-u", "--user", "-g", "--group", "-h", "--host", "-p", "--prompt", "-C", "-D", "-R", "-T", "-U"], 0),
        ["doas"] = (["-u", "-C"], 0),
        ["flock"] = (["-w", "--timeout", "-E", "--conflict-exit-code"], 1),
        ["busybox"] = ([], 0),
        ["xargs"] = (["-a", "-d", "-E", "-I", "-L", "-n", "-P", "-s", "--arg-file", "--delimiter", "--max-args", "--max-procs", "--max-chars"], 0),
    };

    /// <summary>Package tools that run a program: after one of these commands of theirs, or, without any, at once.</summary>
    private static readonly Dictionary<string, string[]> SubRunners = new(StringComparer.Ordinal)
    {
        ["npx"] = [], ["bunx"] = [], ["uvx"] = [], ["npm"] = ["exec", "x"], ["pnpm"] = ["exec", "dlx"], ["yarn"] = ["exec", "dlx"],
        ["uv"] = ["run", "tool"], ["pipx"] = ["run"], ["poetry"] = ["run"], ["bundle"] = ["exec"],
    };

    private static readonly string[] PackageOptions =
        ["-p", "--package", "--from", "--with", "--with-requirements", "--python", "--project", "--directory", "--extra", "--group", "--prefix", "-C", "--dir", "--filter", "-F", "--spec", "--env-file"];

    /// <summary>Options of docker and its compose that take no value; every other one does.</summary>
    private static readonly HashSet<string> ContainerSwitches =
        ["--detach", "--interactive", "--tty", "--rm", "--init", "--privileged", "--read-only", "--publish-all", "--no-healthcheck", "--debug", "--tls", "--verbose", "--no-TTY", "--no-tty",
         "--no-deps", "--build", "--service-ports", "--use-aliases", "--remove-orphans", "--quiet-pull", "--quiet"];

    /// <summary>After <c>--</c> these have paths and patterns. Most others that take it run what follows: <c>npx</c>, <c>kubectl exec</c>, <c>tman run</c>.</summary>
    private static readonly HashSet<string> NamesAfterDashes =
        ["git", "gh", "grep", "egrep", "fgrep", "rg", "ag", "rm", "mv", "cp", "ln", "ls", "cat", "sed", "awk", "head", "tail", "mkdir", "touch", "chmod", "chown", "tar", "echo", "printf", "cd", "set", "test"];

    private static readonly HashSet<char> SshWithValue = [.. "BbcDEeFIiJLlmOopQRSWw"];

    /// <summary>What a program reads: what the line itself is started with, what another program of its pipe writes, or a download.</summary>
    private enum Stdin { Own, Piped, Downloaded }

    private readonly record struct Word(string Text, bool Downloaded);

    private sealed class UnreadableException : Exception;

    private readonly List<CommandPart> _parts = [];
    private int _depth;
    /// <summary>Shells so far that run what they read.</summary>
    private int _readers;

    private CommandParts() { }

    /// <summary>What <paramref name="line"/> runs, or null when that is not certain.</summary>
    public static IReadOnlyList<CommandPart>? Of(string line)
    {
        if (line.Length > MaxChars || line.Contains(Unknown)) return null;
        // The parser looks at each level of $(( )) twice, and goes into each $( by a call: a nest of them is its time and its stack.
        if (line.AsSpan().Count("$((") > MaxArithmetic || line.AsSpan().Count("$(") + line.AsSpan().Count("${") + line.AsSpan().Count('`') > MaxSubstitutions) return null;
        var parts = new CommandParts();
        try { parts.Script(line, Stdin.Own); }
        // The parser says what it can't read by throwing; whatever it was, nothing is known of the line.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        return parts._parts;
    }

    private void Script(string text, Stdin stdin)
    {
        if (++_depth > MaxDepth) throw new UnreadableException();
        if (BashParser.Parse(text.Replace(Unknown.ToString(), UnknownVariable, StringComparison.Ordinal)) is { } command) Walk(command, stdin);
        _depth--;
    }

    /// <param name="stdin">What the command reads.</param>
    private void Walk(BashNode node, Stdin stdin)
    {
        switch (node)
        {
            case BashCommand.Simple c:
                Simple(c, stdin);
                break;
            case BashCommand.Pipeline c:
                foreach (var one in c.Commands)
                {
                    var before = _parts.Count;
                    Walk(one, stdin);
                    stdin = stdin == Stdin.Downloaded || Downloads(before) ? Stdin.Downloaded : Stdin.Piped;
                }
                break;
            case BashCommand.AndOrList c: foreach (var one in c.Commands) Walk(one, stdin); break;
            case BashCommand.CommandList c: foreach (var one in c.Commands) Walk(one, stdin); break;
            case BashCommand.Background c: Walk(c.Inner, stdin); break;
            case BashCommand.Subshell c: Walk(c.Body, stdin); Redirects(c.Redirects); break;
            case BashCommand.BraceGroup c: Walk(c.Body, stdin); Redirects(c.Redirects); break;
            case BashCommand.ShFunction c: Walk(c.Body, stdin); break;
            case BashCommand.If c:
                foreach (var arm in c.Arms) { Walk(arm.Cond, stdin); Walk(arm.Body, stdin); }
                if (c.ElseBody is { } other) Walk(other, stdin);
                Redirects(c.Redirects);
                break;
            case BashCommand.While c: Walk(c.Cond, stdin); Walk(c.Body, stdin); Redirects(c.Redirects); break;
            case BashCommand.ForIn c: Words(c.List); Walk(c.Body, stdin); Redirects(c.Redirects); break;
            case BashCommand.Select c: Words(c.List); Walk(c.Body, stdin); Redirects(c.Redirects); break;
            case BashCommand.ForArith c:
                foreach (var part in new[] { c.Init, c.Cond, c.Step }) if (part is not null) RunsNothing(part.Source);
                Walk(c.Body, stdin);
                Redirects(c.Redirects);
                break;
            case BashCommand.Case c:
                Read(c.Expr);
                foreach (var arm in c.Arms)
                {
                    foreach (var pattern in arm.Patterns) RunsNothing(pattern);
                    Walk(arm.Body, stdin);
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

    private void Simple(BashCommand.Simple c, Stdin stdin)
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
                else if (Read(redirect.Target).Downloaded && redirect.Op == "<") stdin = Stdin.Downloaded;
            }
        if (words.Count > 0) Run(words, stdin, given);
    }

    /// <summary>One program with its arguments, and what that runs in turn.</summary>
    /// <param name="given">The text it is given to read on the line itself.</param>
    private void Run(IReadOnlyList<Word> words, Stdin stdin, IReadOnlyList<string> given)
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
            Add(asked ? false : script?.Downloaded ?? file?.Downloaded ?? (stdin == Stdin.Downloaded && given.Count == 0));
            if (script is { Downloaded: false } text) Script(text.Text, stdin);
            else if (script is null && file is null && !asked)
            {
                // It runs what another program writes, and that is not on the line for certain.
                if (given.Count == 0 && stdin == Stdin.Piped) throw new UnreadableException();
                _readers++;
                foreach (var part in given) Script(part, Stdin.Own);
            }
            return;
        }
        // python3.12 is python.
        if (Interpreters.Contains(program.TrimEnd('.', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9')))
        {
            var operand = arguments.FindIndex(a => a.Text is "-" || !a.Text.StartsWith('-'));
            // With -c, -e, -m or a file the download is only what it reads.
            var reads = operand >= 0 ? texts[operand] == "-" : texts.All(t => t is "-u" or "-I" or "-E" or "-s" or "-B");
            Add(operand >= 0 && arguments[operand].Downloaded || stdin == Stdin.Downloaded && given.Count == 0 && reads);
            // python3 -m twine upload
            if (Array.IndexOf(texts, "-m") is >= 0 and var module && module == operand - 1) Run(arguments[operand..], stdin, given);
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
            if (!downloaded) Script(string.Join(' ', texts), stdin);
            return;
        }
        // What the parser makes of `...` with a mistake in it: a message, and not what was written there.
        if (program == "printf" && texts.Any(t => t.Contains(": command substitution: line ", StringComparison.Ordinal))) throw new UnreadableException();
        Add();
        if (program == "trap")
        {
            if (arguments.FirstOrDefault(a => a.Text != "--") is { Text: { Length: > 0 } text } && !text.StartsWith('-')) Script(text, Stdin.Own);
        }
        else if (program == "ssh")
        {
            var at = 0;
            while (at < texts.Length && texts[at].StartsWith('-')) at += texts[at].Length == 2 && SshWithValue.Contains(texts[at][1]) ? 2 : 1;
            // After the host: what the other computer's shell is given.
            if (at + 1 < texts.Length) Remote(string.Join(' ', texts.Skip(at + 1)), stdin, given);
            else if (at < texts.Length)
            {
                if (given.Count == 0 && stdin != Stdin.Own) throw new UnreadableException();
                foreach (var part in given) Script(part, Stdin.Own);
            }
        }
        else if (program is "find" or "fd" or "fdfind")
        {
            for (var at = 0; at < texts.Length; at++)
            {
                if (texts[at] is not ("-exec" or "-execdir" or "-ok" or "-okdir" or "-x" or "-X" or "--exec" or "--exec-batch")) continue;
                var end = at + 1;
                while (end < texts.Length && texts[end] != ";" && !(texts[end] == "+" && texts[end - 1] == "{}")) end++;
                if (end > at + 1) Run(arguments[(at + 1)..end], Stdin.Own, []);
                at = end;
            }
        }
        else if (program == "watch")
        {
            var at = PastOptions(texts, "-n", "--interval");
            if (at < texts.Length) Script(string.Join(' ', texts.Skip(at)), Stdin.Own);
        }
        else if (program == "git") InGit(texts);
        else if (program is "docker" or "podman" or "docker-compose") InContainer(program, texts, stdin, given);
        else if (SubRunners.TryGetValue(program, out var commands))
        {
            var at = PastOptions(texts, PackageOptions);
            if (commands.Length > 0)
            {
                if (at >= texts.Length || !commands.Contains(texts[at])) return;
                // uv tool run
                if (texts[at] == "tool" && (++at >= texts.Length || texts[at] != "run")) return;
                at++;
                at += PastOptions(texts[at..], PackageOptions);
            }
            if (at < texts.Length) Run(arguments[at..], stdin, given);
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
            if (at < texts.Length) Run(arguments[at..], program == "xargs" ? Stdin.Own : stdin, program == "xargs" ? [] : given);
        }
        else if (!NamesAfterDashes.Contains(program) && Array.IndexOf(texts, "--") is >= 0 and var dashes && dashes + 1 < texts.Length)
            Handed(arguments[(dashes + 1)..]);
    }

    /// <summary>What a program is given after <c>--</c>: a command, or a line for a shell. Options are for the program itself.</summary>
    private void Handed(List<Word> words)
    {
        if (words[0].Text.StartsWith('-')) return;
        if (words[0].Text.Contains(' ')) Script(string.Join(' ', words.Select(w => w.Text)), Stdin.Own);
        else Run(words, Stdin.Own, []);
    }

    /// <summary>How many words the options before the first other word are.</summary>
    private static int PastOptions(string[] texts, params string[] withValue)
    {
        var at = 0;
        while (at < texts.Length && texts[at].Length > 1 && texts[at][0] == '-')
        {
            if (texts[at] == "--") return at + 1;
            at += withValue.Contains(texts[at]) ? 2 : 1;
        }
        return Math.Min(at, texts.Length);
    }

    /// <summary>The commands git is given to run.</summary>
    private void InGit(string[] texts)
    {
        var (command, rest) = CommandBlocklist.Git(new CommandPart("git", texts));
        if (command == "submodule" && rest.ToList().IndexOf("foreach") is >= 0 and var each)
            Script(string.Join(' ', rest.Skip(each + 1).SkipWhile(a => a.StartsWith('-'))), Stdin.Own);
        else if (command == "bisect" && rest.FirstOrDefault() == "run") Script(string.Join(' ', rest.Skip(1)), Stdin.Own);
        else if (command == "rebase")
            for (var at = 0; at < rest.Count; at++)
            {
                if (rest[at] is "-x" or "--exec" && at + 1 < rest.Count) Script(rest[++at], Stdin.Own);
                else if (rest[at].StartsWith("--exec=", StringComparison.Ordinal)) Script(rest[at]["--exec=".Length..], Stdin.Own);
            }
    }

    /// <summary>What <c>docker exec</c> and <c>docker run</c>, compose's too, run in a container.</summary>
    private void InContainer(string program, string[] texts, Stdin stdin, IReadOnlyList<string> given)
    {
        var at = 0;
        void Options()
        {
            while (at < texts.Length && texts[at].Length > 1 && texts[at][0] == '-')
                at += texts[at].Contains('=') || ContainerSwitches.Contains(texts[at]) || texts[at][1] != '-' && texts[at].AsSpan(1).TrimStart("ditqTDP").IsEmpty ? 1 : 2;
        }
        Options();
        while (at < texts.Length && texts[at] is "compose" or "container") { at++; Options(); }
        if (at >= texts.Length || texts[at] is not ("exec" or "run")) return;
        at++;
        Options();
        // Past the container, service or image. Options there are for what the image runs by itself.
        if (++at < texts.Length && !texts[at].StartsWith('-')) Run([.. texts.Skip(at).Select(t => new Word(t, false))], stdin, given);
    }

    /// <summary>A line for the shell of another computer, which reads what ssh is given.</summary>
    private void Remote(string line, Stdin stdin, IReadOnlyList<string> given)
    {
        var before = _readers;
        Script(line, given.Count > 0 ? Stdin.Own : stdin);
        // "ssh box bash -s" with a here-document: the shell over there runs it.
        if (_readers > before)
            foreach (var part in given) Script(part, Stdin.Own);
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
                    // bash -co pipefail '...': the value comes before the script.
                    var script = at + (text.Contains('o') ? 2 : 1);
                    while (script < arguments.Count && arguments[script].Text.StartsWith('-')) script += arguments[script].Text.EndsWith('o') ? 2 : 1;
                    return script < arguments.Count ? (arguments[script], null, false) : throw new UnreadableException();
                }
                // What follows -s are the script's arguments: the script itself is read.
                if (text[0] == '-' && text[1] != '-' && text.Contains('s')) return (null, null, false);
                // bash -euo pipefail
                if (text is "--rcfile" or "--init-file" || text[1] != '-' && (text.Contains('o') || text.Contains('O'))) at++;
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
        // A number is the value of an option this does not know.
        if (name.Length == 0 || name[0] == '-' || name.All(char.IsAsciiDigit) || name.Contains(Unknown)) throw new UnreadableException();
        // npx vsce@latest
        if (name.IndexOf('@', 1) is > 0 and var version) name = name[..version];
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
        Walk(body, Stdin.Own);
        return Downloads(before);
    }

    /// <summary>Text the parser left as it was written: with a command in it, nothing is known of the line.</summary>
    private static void RunsNothing(string? text)
    {
        if (text is not null && (text.Contains("$(", StringComparison.Ordinal) || text.Contains('`'))) throw new UnreadableException();
    }
}
