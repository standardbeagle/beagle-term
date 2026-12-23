using BeagleTerm.SessionServer.Checks;
using BeagleTerm.SessionServer.Projects;

namespace BeagleTerm.SessionServer.Work;

/// <summary>What a piece of running work is, for the picture on its dock item.</summary>
internal static class WorkKinds
{
    public const string Agent = "agent", Server = "server", Test = "test", Lint = "lint", Build = "build",
        Script = "script", Monitor = "monitor", Job = "job", Terminal = "terminal", Command = "command";

    /// <summary>The kinds a config line may name.</summary>
    public static readonly string[] All = [Agent, Server, Test, Lint, Build, Script, Monitor, Job, Terminal, Command];
}

/// <summary>How a piece of work is drawn in the dock until the user says otherwise.</summary>
internal static class WorkViews
{
    /// <summary>A small live picture: something worth a glance while it runs.</summary>
    public const string Mini = "mini";
    /// <summary>An icon: work that is quiet until it ends.</summary>
    public const string Icon = "icon";
    public static readonly string[] All = [Mini, Icon];
}

/// <summary>What is known about one piece of work. Everything but the command is a fact read from the running program.</summary>
/// <param name="Agent">The agent the terminal runs, when it runs one.</param>
/// <param name="FullScreen">The program has taken the whole screen (the alternate buffer).</param>
/// <param name="IsJob">A PowerShell job.</param>
/// <param name="HasTerminal">It runs in a terminal; false for a command or job of a session.</param>
internal sealed record WorkFacts(string? Program, IReadOnlyList<string>? Args = null, string? Agent = null,
    bool FullScreen = false, bool IsJob = false, bool HasTerminal = false);

/// <summary>
/// The answer: <see cref="Kind"/> picks the icon, <see cref="View"/> the default view, and <see cref="Key"/> names
/// the command for a choice the user makes ("always show pnpm dev as an icon"), flags and paths left out.
/// </summary>
internal sealed record WorkKind(string Kind, string View, string Key)
{
    public object Wire() => new { kind = Kind, view = View, commandKey = Key };
}

/// <summary>
/// The one rule for what a dock item is and how it is first drawn. The window, <c>bctl</c> and the phone ask; none of
/// them has a list of program names of its own.
/// <para>
/// In order: the user's own <c>dock</c> lines, a trusted project's, then what the daemon knows (the agent it found,
/// what the Checks table says of the command, whether the program took the whole screen), and only then the short name
/// lists below. A name list can never be complete, so each entry is one a fact cannot tell: a server and a quiet script
/// look the same from outside.
/// </para>
/// </summary>
internal static class WorkKindRule
{
    private const int MaxDepth = 4;
    internal const int MaxKeyChars = 64;

    private static readonly HashSet<string> Monitors = new(StringComparer.Ordinal)
    {
        "htop", "top", "btop", "btm", "bottom", "gotop", "atop", "glances", "nvtop", "iotop", "iftop", "nethogs", "bmon", "nload",
        "k9s", "lazydocker", "ctop", "watch", "viddy", "nvidia-smi", "vmstat", "iostat", "dstat", "powertop", "bandwhich",
    };

    /// <summary>Programs that take the whole screen to be worked in, not watched.</summary>
    private static readonly HashSet<string> Interactive = new(StringComparer.Ordinal)
    {
        "vim", "vi", "nvim", "nano", "emacs", "micro", "hx", "helix", "less", "more", "man", "most", "lazygit", "tig", "mc", "ranger", "yazi", "fzf", "tmux", "screen",
    };

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "bash", "sh", "zsh", "fish", "dash", "ksh", "pwsh", "powershell", "cmd", "nu", "wsl", "ssh" };

    private static readonly HashSet<string> Servers = new(StringComparer.Ordinal)
    {
        "vite", "serve", "http-server", "live-server", "browser-sync", "nodemon", "uvicorn", "gunicorn", "hypercorn", "waitress-serve", "daphne", "celery",
        "caddy", "nginx", "httpd", "traefik", "redis-server", "postgres", "mongod", "mysqld", "ngrok", "cloudflared", "storybook", "air", "json-server", "wrangler", "ollama",
    };

    /// <summary>Tools that serve only under one of these words.</summary>
    private static readonly Dictionary<string, string[]> ServerWords = new(StringComparer.Ordinal)
    {
        ["next"] = ["dev", "start"], ["nuxt"] = ["dev", "start", "preview"], ["astro"] = ["dev", "preview"], ["remix"] = ["dev"], ["ng"] = ["serve"], ["webpack"] = ["serve"],
        ["rails"] = ["server", "s"], ["flask"] = ["run"], ["hugo"] = ["server", "serve"], ["jekyll"] = ["serve"], ["mkdocs"] = ["serve"],
        ["dotnet"] = ["run", "watch"], ["fastapi"] = ["dev", "run"], ["kubectl"] = ["port-forward", "proxy"], ["docker-compose"] = ["up"], ["deno"] = ["serve"],
    };

    private static readonly HashSet<string> Interpreters = new(StringComparer.Ordinal)
    {
        "python", "python3", "py", "node", "deno", "bun", "ruby", "perl", "php", "tsx", "ts-node", "rscript", "lua", "bash", "sh", "zsh", "fish", "pwsh", "powershell", "groovy", "swift",
    };

    private static readonly string[] ScriptEndings = [".sh", ".bash", ".zsh", ".fish", ".ps1", ".bat", ".cmd", ".py", ".rb", ".pl", ".js", ".mjs", ".cjs", ".ts", ".mts", ".csx", ".lua"];

    private static readonly string[] ServerScripts = ["dev", "start", "serve", "server", "preview", "storybook", "backend", "frontend", "watch:server"];

    public static WorkKind Describe(WorkFacts facts, IReadOnlyList<DockLine>? configured = null, IReadOnlyList<ConfiguredRecognizer>? recognizers = null)
    {
        var words = Unwrap(WordsOf(facts));
        var key = KeyOf(words, facts);
        var (kind, view) = Decide(facts, words, recognizers);
        if (MatchConfigured(words, configured) is { } line)
        {
            // A line that names a kind and no view takes that kind's own view.
            if (line.Kind is not null && line.Kind != kind) (kind, view) = (line.Kind, ViewOf(line.Kind));
            view = line.View ?? view;
        }
        return new WorkKind(kind, view, key);
    }

    /// <summary>The command itself, out of its wrappers.</summary>
    internal static List<string> CommandWords(string? line) => Unwrap(WordsOf(new WorkFacts(line)));

    private static (string Kind, string View) Decide(WorkFacts facts, List<string> words, IReadOnlyList<ConfiguredRecognizer>? recognizers)
    {
        if (!string.IsNullOrEmpty(facts.Agent)) return As(WorkKinds.Agent);
        if (words.Count == 0) return As(facts.IsJob ? WorkKinds.Job : facts.HasTerminal ? WorkKinds.Terminal : WorkKinds.Command);

        // What the Checks chip files the run under, so the two never disagree about a command.
        if (CheckRecognizer.Recognize(words[0], words.Skip(1).ToList(), recognizers) is { } check)
            return As(check.Kind switch { CheckKinds.Test => WorkKinds.Test, CheckKinds.Lint => WorkKinds.Lint, _ => WorkKinds.Build });

        var program = CheckRecognizer.ProgramName(words[0]);
        if (Interactive.Contains(program)) return (WorkKinds.Terminal, facts.FullScreen ? WorkViews.Mini : WorkViews.Icon);
        if (IsServer(program, words)) return As(WorkKinds.Server);
        if (Monitors.Contains(program) || Follows(program, words) || facts.FullScreen) return As(WorkKinds.Monitor);
        if (IsBuild(program, words)) return As(WorkKinds.Build);
        if (IsScript(program, words)) return As(WorkKinds.Script);
        if (facts.IsJob) return As(WorkKinds.Job);
        if (Shells.Contains(program)) return As(WorkKinds.Terminal);
        return As(WorkKinds.Command);
    }

    private static (string, string) As(string kind) => (kind, ViewOf(kind));

    /// <summary>A mini for what changes while you look; an icon for what stays quiet until it ends or breaks.</summary>
    internal static string ViewOf(string kind) => kind switch
    {
        WorkKinds.Agent or WorkKinds.Monitor or WorkKinds.Test or WorkKinds.Lint or WorkKinds.Build or WorkKinds.Script => WorkViews.Mini,
        _ => WorkViews.Icon,
    };

    // ---- the command line ----------------------------------------------------------------------------

    private static List<string> WordsOf(WorkFacts facts)
    {
        if (string.IsNullOrWhiteSpace(facts.Program)) return [];
        // A command given as one line (a session's command, a job's text) is split; an argv is already words.
        if (facts.Args is null or { Count: 0 }) return SplitLine(facts.Program);
        return [facts.Program, .. facts.Args.Take(64)];
    }

    /// <summary>A line's words, without the steps that only say where it runs: <c>cd web &amp;&amp; pnpm dev</c> is <c>pnpm dev</c>.</summary>
    private static List<string> SplitLine(string line)
    {
        for (var i = 0; i < MaxDepth; i++)
        {
            var words = CheckRecognizer.SplitCommandLine(line);
            if (words.Count == 0 || words[0].ToLowerInvariant() is not ("cd" or "pushd" or "set-location" or "export" or "source" or ".")) return words;
            var end = line.IndexOfAny([';', '&']);
            var next = end < 0 ? string.Empty : line[end..].TrimStart(';', '&', ' ', '\t');
            if (next.Length == 0) return words;
            line = next;
        }
        return CheckRecognizer.SplitCommandLine(line);
    }

    /// <summary>
    /// The command inside its wrappers: assignments, <c>sudo</c> and its like, <c>sh -c "…"</c>, <c>npx</c>,
    /// <c>uv run</c>, and an unknown launcher's <c>--</c>.
    /// </summary>
    internal static List<string> Unwrap(List<string> words, int depth = 0)
    {
        var i = 0;
        while (i < words.Count && (CheckRecognizer.IsAssignment(words[i]) || words[i] == "&"
               || CheckRecognizer.ProgramName(words[i]) is "env" or "time" or "nice" or "sudo" or "nohup" or "exec" or "stdbuf" or "caffeinate"))
        {
            i++;
            while (i < words.Count && words[i].StartsWith('-')) i++;
        }
        var rest = words.Skip(i).ToList();
        if (rest.Count == 0 || depth >= MaxDepth) return rest;

        var program = CheckRecognizer.ProgramName(rest[0]);
        if (Shells.Contains(program))
        {
            var at = rest.FindIndex(1, w => IsCommandFlag(program, w));
            if (at > 0 && at + 1 < rest.Count)
            {
                // sh -c takes one string; pwsh -Command takes everything after it.
                var line = program is "pwsh" or "powershell" or "cmd" ? string.Join(' ', rest.Skip(at + 1)) : rest[at + 1];
                var inner = SplitLine(line);
                return inner.Count == 0 ? rest : Unwrap(inner, depth + 1);
            }
            return rest;
        }
        if (program is "npx" or "pnpx" or "bunx" || (program is "uv" or "poetry" or "pipenv" && rest.Count > 2 && rest[1] == "run"))
        {
            var inner = rest.Skip(program is "npx" or "pnpx" or "bunx" ? 1 : 2).SkipWhile(w => w.StartsWith('-')).ToList();
            return inner.Count == 0 ? rest : Unwrap(inner, depth + 1);
        }
        // A launcher nothing here knows, whose command follows the dashes: run-elsewhere --name t -- dotnet test.
        // Only for a command that says what it is, so git log -- notes.sh stays git.
        var dashes = rest.IndexOf("--");
        if (dashes > 0 && dashes + 1 < rest.Count && !SaysWhatItIs(rest))
        {
            // The command may be one quoted word after the dashes.
            var inner = rest.Skip(dashes + 1).ToList();
            inner = Unwrap(inner.Count == 1 ? SplitLine(inner[0]) : inner, depth + 1);
            if (SaysWhatItIs(inner)) return inner;
        }
        return rest;
    }

    private static bool SaysWhatItIs(List<string> words)
    {
        if (words.Count == 0) return false;
        var program = CheckRecognizer.ProgramName(words[0]);
        return CheckRecognizer.Recognize(words[0], words.Skip(1).ToList(), null) is not null
            || IsServer(program, words) || Monitors.Contains(program) || Follows(program, words);
    }

    private static bool IsCommandFlag(string shell, string word) => shell switch
    {
        "pwsh" or "powershell" => word.Equals("-c", StringComparison.OrdinalIgnoreCase) || word.Equals("-Command", StringComparison.OrdinalIgnoreCase),
        "cmd" => word.Equals("/c", StringComparison.OrdinalIgnoreCase) || word.Equals("/k", StringComparison.OrdinalIgnoreCase),
        "wsl" or "ssh" => false,
        // -c, -lc, -ec: short flags with a c among them.
        _ => word.Length is > 1 and <= 5 && word[0] == '-' && word[1] != '-' && word.Contains('c'),
    };

    private static List<string> Positional(List<string> words) => words.Skip(1).Where(w => !w.StartsWith('-')).ToList();

    private static bool IsServer(string program, List<string> words)
    {
        var rest = Positional(words);
        var first = rest.FirstOrDefault()?.ToLowerInvariant();
        if (program == "vite") return first is null or "dev" or "serve" or "preview";
        if (Servers.Contains(program)) return true;
        if (ServerWords.TryGetValue(program, out var allowed) && first is not null && allowed.Contains(first)) return true;
        if (program == "docker") return first == "compose" && rest.Contains("up");
        if (program is "python" or "python3" or "py")
            return words.Contains("http.server") || words.Contains("uvicorn") || rest.Contains("runserver");
        if (program == "php") return words.Contains("-S") || (rest.Contains("artisan") && rest.Contains("serve"));
        if (program is "npm" or "pnpm" or "yarn" or "bun") return ScriptName(rest) is { } script && IsServerName(script);
        // A name given to a tman run says what it is: tman run --name backend.
        if (program == "tman" && first == "run")
            return NamedValue(words, "--name") is { } name && IsServerName(name) || NamedValue(words, "--alias") is { } alias && IsServerName(alias);
        return false;
    }

    private static bool IsServerName(string name)
    {
        var n = name.ToLowerInvariant();
        return ServerScripts.Any(s => n == s || n.StartsWith(s + ":", StringComparison.Ordinal) || n.StartsWith(s + "-", StringComparison.Ordinal)
            || n.EndsWith(":" + s, StringComparison.Ordinal) || n.EndsWith("-" + s, StringComparison.Ordinal));
    }

    private static string? NamedValue(List<string> words, string flag)
    {
        var at = words.IndexOf(flag);
        return at >= 0 && at + 1 < words.Count ? words[at + 1] : null;
    }

    private static string? ScriptName(List<string> positional) =>
        positional.Count == 0 ? null : positional[0] is "run" or "run-script" ? positional.ElementAtOrDefault(1) : positional[0];

    /// <summary>A command that keeps printing what happens elsewhere: a followed log, live figures.</summary>
    private static bool Follows(string program, List<string> words)
    {
        var first = Positional(words).FirstOrDefault();
        return program switch
        {
            "tail" or "journalctl" => words.Any(w => w is "-f" or "-F" or "--follow" || (w.Length > 1 && w[0] == '-' && w[1] != '-' && w.Contains('f'))),
            "dmesg" => words.Any(w => w is "-w" or "-W" or "--follow"),
            "docker" or "podman" => first is "stats" or "events" || (words.Contains("logs") && words.Any(w => w is "-f" or "--follow")),
            "kubectl" => first is "top" || words.Any(w => w is "-w" or "--watch") || (first == "logs" && words.Any(w => w is "-f" or "--follow")),
            "get-content" or "gc" => words.Any(w => w.Equals("-Wait", StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    private static bool IsBuild(string program, List<string> words)
    {
        var first = Positional(words).FirstOrDefault();
        return program switch
        {
            "vite" or "next" or "astro" or "nuxt" or "ng" or "hugo" => first is "build" or "export",
            "docker" or "podman" => first is "build" or "buildx",
            "webpack" or "rollup" or "esbuild" or "swc" or "turbo" or "bazel" or "gcc" or "g++" or "clang" or "rustc" or "javac" or "sass" => true,
            _ => false,
        };
    }

    private static bool IsScript(string program, List<string> words)
    {
        if (HasScriptEnding(words[0])) return true;
        var rest = Positional(words);
        if (Interpreters.Contains(program)) return words.Contains("-m") || rest.Any(HasScriptEnding);
        // pnpm import: one of the project's own scripts.
        return program is "npm" or "pnpm" or "yarn" or "bun" && ScriptName(rest) is { } s
            && s is not ("install" or "i" or "add" or "ci" or "remove" or "update" or "up" or "upgrade" or "audit" or "outdated" or "publish" or "login");
    }

    private static bool HasScriptEnding(string word) => ScriptEndings.Any(e => word.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    // ---- the key a choice is kept under ---------------------------------------------------------------

    /// <summary>
    /// The program and the word that says which of its jobs this is: <c>pnpm dev</c>, <c>dotnet test</c>,
    /// <c>python import.py</c>, <c>htop</c>. Never a flag's value, a path or an address: the key is kept in settings.
    /// </summary>
    internal static string KeyOf(List<string> words, WorkFacts facts)
    {
        if (words.Count == 0) return facts.IsJob ? "job" : string.Empty;
        var program = FileName(CheckRecognizer.ProgramName(words[0]));
        if (HasScriptEnding(words[0])) program = FileName(words[0]).ToLowerInvariant();
        // Only the word directly after the program: anything later may be a flag's value.
        var next = words.ElementAtOrDefault(1);
        if (next is "run" or "run-script" or "-m" or "-File" or "-file") next = words.ElementAtOrDefault(2);
        var word = next is null || next.StartsWith('-') ? null
            : HasScriptEnding(next) ? FileName(next)
            : IsPlainWord(next) ? next : null;
        var key = word is null ? program : program + " " + word;
        return key.Length <= MaxKeyChars ? key : key[..MaxKeyChars];
    }

    private static string FileName(string word)
    {
        var slash = Math.Max(word.LastIndexOf('/'), word.LastIndexOf('\\'));
        return slash >= 0 ? word[(slash + 1)..] : word;
    }

    private static bool IsPlainWord(string word) =>
        word.Length is > 0 and <= 24 && char.IsAsciiLetter(word[0]) && word.All(c => char.IsAsciiLetter(c) || c is '-' or ':' or '_');

    // ---- config ---------------------------------------------------------------------------------------

    private static DockLine? MatchConfigured(List<string> words, IReadOnlyList<DockLine>? configured)
    {
        if (configured is not { Count: > 0 } || words.Count == 0) return null;
        var program = CheckRecognizer.ProgramName(words[0]);
        var positional = Positional(words);
        return configured.FirstOrDefault(c => CheckRecognizer.Fits(c.Words, program, positional));
    }
}
