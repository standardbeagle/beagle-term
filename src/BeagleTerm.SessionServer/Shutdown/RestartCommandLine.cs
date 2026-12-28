using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// A command line as the restart record may keep it on disk: the program, and its arguments only when it is known that they
/// hold no secret. A withheld line is still named, so the user is told what ran; it cannot be offered to run again.
/// </summary>
internal sealed partial record RestartCommandLine
{
    /// <summary>The program's short name (<c>npm</c>), never a path or an argument.</summary>
    public required string Program { get; init; }
    /// <summary>The whole command, program first; null when it is withheld.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Argv { get; init; }

    internal const int MaxChars = 4096;
    internal const int MaxArgs = 256;
    private const int MaxProgramChars = 64;

    /// <summary>The line of <paramref name="argv"/> (program first), or null when there is none.</summary>
    internal static RestartCommandLine? Of(IReadOnlyList<string>? argv)
    {
        if (argv is null || argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0])) return null;
        argv = AsTyped(argv);
        var program = ActivityClassifier.ProgramName(argv[0]) ?? "";
        // A program that is a secret, or an assignment standing in for one, is named by nothing at all.
        if (program.Length is 0 or > MaxProgramChars || program.Contains('=') || ScreenRedactor.HoldsCredential(program)) return null;
        return new() { Program = program, Argv = MayBeKept(program, argv) ? [.. argv] : null };
    }

    internal RestartCommandLine WithoutArguments() => this with { Argv = null };

    /// <summary>
    /// The words a person types for a program its own script starts through an interpreter: <c>npm run dev</c> runs as
    /// <c>node …/npm-cli.js run dev</c>, or (npm renames itself) as the single word <c>npm run dev</c>.
    /// </summary>
    private static IReadOnlyList<string> AsTyped(IReadOnlyList<string> argv)
    {
        if (argv.Count == 1 && !Path.IsPathRooted(argv[0]) && argv[0].Contains(' '))
            return argv[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (argv.Count < 2 || ActivityClassifier.ProgramName(argv[0])?.ToLowerInvariant() is not ("node" or "nodejs")) return argv;
        var script = argv[1].Replace('\\', '/').Split('/')[^1];
        return PackageRunner().Match(script) is { Success: true } m ? [m.Groups[1].Value, .. argv.Skip(2)] : argv;
    }

    [GeneratedRegex(@"^(npm|npx|pnpm|pnpx|yarn)(?:-cli)?(?:\.c?js)?$")]
    private static partial Regex PackageRunner();

    /// <summary>
    /// Stricter than what may be shown: this is a file. No list of the ways to pass a password is complete
    /// (<c>sqlcmd -P x</c>, <c>net use \\srv\share x</c>), so arguments are kept only for programs that take none of that,
    /// and for any other program only when each of them says nothing (<see cref="SaysNothing"/>). Every tool that signs in or
    /// reaches another computer is such an other program. What is kept must still not look like a secret.
    /// </summary>
    private static bool MayBeKept(string program, IReadOnlyList<string> argv)
    {
        if (argv.Count > MaxArgs || argv.Sum(a => (long)a.Length + 1) > MaxChars) return false;
        if (argv.Any(a => a.Any(char.IsControl)) || ScreenRedactor.HoldsCredential(string.Join(' ', argv))) return false;
        if (argv.Skip(1).Any(a => ScreenRedactor.HoldsCredential(a) || SecretName().IsMatch(a) || UrlWithMore().IsMatch(a))) return false;
        IReadOnlyList<string> args = [.. argv.Skip(1)];
        return args.Count == 0 || PlainShell.Is(argv[0], args) || IsKnown(program, args) || SaysNothing(args);
    }

    private static readonly HashSet<string> Viewers = new(StringComparer.OrdinalIgnoreCase)
        { "vi", "vim", "nvim", "nano", "emacs", "less", "more", "tail", "head", "cat", "man", "top", "htop", "btop", "sleep", "ping" };
    private static readonly HashSet<string> Builders = new(StringComparer.OrdinalIgnoreCase)
        { "make", "cmake", "ninja", "msbuild", "dotnet", "cargo", "go", "gradle", "gradlew", "mvn", "mvnw" };
    private static readonly HashSet<string> WebTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "npm", "pnpm", "yarn", "bun", "vite", "vitest", "jest", "next", "nuxt", "astro", "remix", "svelte-kit", "storybook", "webpack",
        "tsc", "eslint", "prettier", "playwright", "turbo", "nx", "ng",
    };
    private static readonly HashSet<string> PackageRunners = new(StringComparer.OrdinalIgnoreCase) { "npx", "pnpx", "bunx" };
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase) { "node", "nodejs", "tsx", "ts-node", "nodemon", "python", "python3", "py", "ruby" };
    /// <summary>Run a script of the project by its name, and hand it everything after that.</summary>
    private static readonly HashSet<string> ScriptRunners = new(StringComparer.OrdinalIgnoreCase) { "npm", "pnpm", "yarn", "bun" };
    /// <summary>What <c>dotnet run</c> takes for itself, with a value.</summary>
    private static readonly HashSet<string> DotnetRunValued = new(StringComparer.Ordinal)
        { "--project", "-c", "--configuration", "-f", "--framework", "-r", "--runtime", "--launch-profile", "-lp" };
    /// <summary>What a tool of the lists above does with an account, or passes on to a program nobody listed.</summary>
    private static readonly HashSet<string> SignInWords = new(StringComparer.OrdinalIgnoreCase)
        { "login", "adduser", "add-user", "config", "set", "publish", "push", "nuget", "user-secrets", "auth", "exec", "dlx", "x" };

    private static bool IsKnown(string program, IReadOnlyList<string> args)
    {
        if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) program = program[..^4];
        if (PackageRunners.Contains(program))
        {
            if (args[0] is "-y" or "--yes") args = [.. args.Skip(1)];
            return args.Count > 0 && WebTools.Contains(args[0].Split('@')[0]) && IsKnown(args[0].Split('@')[0], [.. args.Skip(1)]);
        }
        // The script, and what is passed to it: that is a program nobody knows.
        if (Interpreters.Contains(program))
            return args[0].StartsWith('-') ? args[0] == "-m" && args.Count > 1 && SaysNothing([.. args.Skip(2)]) : SaysNothing([.. args.Skip(1)]);
        if (Viewers.Contains(program)) return true;
        var web = WebTools.Contains(program);
        if (!web && !Builders.Contains(program)) return false;
        if (args.Any(SignInWords.Contains)) return false;
        var passedOn = args.ToList().IndexOf("--");
        if (passedOn < 0 && args.Count > 0)
        {
            if (ScriptRunners.Contains(program)) passedOn = args[0] == "run" ? 1 : 0;
            else if (args[0] == "run" && program.Equals("go", StringComparison.OrdinalIgnoreCase)) passedOn = 1;
            else if (args[0] == "run" && program.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                passedOn = 0;
                while (passedOn + 2 < args.Count && DotnetRunValued.Contains(args[passedOn + 1])) passedOn += 2;
            }
        }
        if (passedOn >= 0 && !SaysNothing([.. args.Skip(passedOn + 1)])) return false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            // A value nobody can judge: make DB=x, gradle -Pdb=x.
            if (Assigned().Match(a) is { Success: true } m && !Harmless().IsMatch(m.Groups[1].Value)) return false;
            // A web tool's -p is a port or a password.
            if (web && ShortWithValue().Match(a) is { Success: true } s)
            {
                var value = s.Groups[1].Value is { Length: > 0 } attached ? attached : i + 1 < args.Count ? args[i + 1] : "";
                if (value.Length > 0 && !value.StartsWith('-') && !Harmless().IsMatch(value)) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Arguments that can carry nothing, whatever the program does with them: the names of options, a port, an address of
    /// this computer, a conversation's id, a usual verb.
    /// </summary>
    private static bool SaysNothing(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
            if (!Nothing().IsMatch(args[i]) && !(i > 0 && args[i - 1] is "--port" && Harmless().IsMatch(args[i]))) return false;
        return true;
    }

    [GeneratedRegex(@"^(?:--[a-zA-Z][a-zA-Z\-]{0,31}(?:=(?:true|false))?|--port=\d{1,5}|(?:localhost|127\.0\.0\.1|0\.0\.0\.0)(?::\d{1,5})?|[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|run|runserver|serve|server|dev|start|test|build|watch|up)$")]
    private static partial Regex Nothing();

    [GeneratedRegex(@"(?i)^(?:\d{1,9}|true|false|on|off|debug|release|dev|development|test|prod|production|x64|x86|arm64|anycpu)$")]
    private static partial Regex Harmless();

    [GeneratedRegex(@"^(?:-[PD]|(?:--?|/)p(?:roperty)?:)?[A-Za-z_][\w.\-]*=(.*)$", RegexOptions.Singleline)]
    private static partial Regex Assigned();

    [GeneratedRegex(@"^-[pPuUkaH](.*)$", RegexOptions.Singleline)]
    private static partial Regex ShortWithValue();

    /// <summary>An address with an account or a query in it.</summary>
    [GeneratedRegex(@"://[^/]*@|://.*\?")]
    private static partial Regex UrlWithMore();

    /// <summary>An option or an assignment whose name says secret: <c>--db-password</c>, <c>/token:x</c>, <c>API_KEY=x</c>.</summary>
    [GeneratedRegex(@"(?i)^(?:(?:--?|/)[\w.\-]*(?:pass(?:word|wd|phrase)?|pwd|secret|token|pin|otp|api[_\-]?key|access[_\-]?key|private[_\-]?key|credentials?|auth)(?:[=:].*)?$|[\w.\-:]*(?:pass(?:word|wd|phrase)?|pwd|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|credentials?)[\w.\-]*=)")]
    private static partial Regex SecretName();

    /// <summary>A name or a folder as the record may keep it: null when it holds a secret or is too long to be one.</summary>
    internal static string? Text(string? text, int max) =>
        text is { Length: > 0 } && text.Length <= max && !text.Any(char.IsControl) && !SecretText.ContainsHeldValue(text)
            && !ScreenRedactor.HoldsCredential(text) ? text : null;
}
