namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// Decides, from a command line alone, whether a terminal is running a build, test or lint — the one
/// table for it. The GUI used to guess from output lines it happened to see (<c>BuiltInWatchRules</c>);
/// the daemon sees every byte whether or not a window is attached, so the decision lives here, once.
///
/// <para>
/// Only the command is read: never the environment, never a file. A wrapper the table does not know
/// (<c>./build.sh</c>) is not a check; a tool or agent that knows better says so with <c>check.report</c>.
/// </para>
/// </summary>
internal static class CheckRecognizer
{
    /// <summary>What a recognised command is: its kind, the tool named for it, and the output families to parse.</summary>
    internal sealed record Recognition(string Kind, string Tool, CheckParserFamilies Families);

    private const int MaxWords = 64;

    /// <summary>A recognition for <paramref name="program"/> + <paramref name="args"/>, or null when it is not a check.</summary>
    public static Recognition? Recognize(string? program, IReadOnlyList<string>? args)
    {
        if (string.IsNullOrWhiteSpace(program)) return null;
        var words = new List<string>(1 + (args?.Count ?? 0));
        // A process.spawn whose command is a whole line (an adopted command terminal) is split here.
        if (args is null or { Count: 0 } && program.AsSpan().IndexOfAny(' ', '\t') >= 0)
            words.AddRange(SplitCommandLine(program));
        else
        {
            words.Add(program);
            if (args is not null) words.AddRange(args.Take(MaxWords));
        }
        return RecognizeWords(words, depth: 0);
    }

    /// <summary>A command line as one string (a PowerShell line, a shell line).</summary>
    public static Recognition? RecognizeLine(string? line)
        => string.IsNullOrWhiteSpace(line) ? null : RecognizeWords(SplitCommandLine(line), depth: 0);

    private static Recognition? RecognizeWords(List<string> words, int depth)
    {
        if (depth > 3) return null;
        var i = 0;
        // Leading assignments (CI=1 dotnet test) and wrappers that only run what follows.
        while (i < words.Count && (IsAssignment(words[i]) || ProgramName(words[i]) is "env" or "time" or "nice" or "sudo"))
            i++;
        if (i >= words.Count) return null;

        var prog = ProgramName(words[i]);
        var rest = words.Skip(i + 1).ToList();
        var sub = FirstNonFlag(rest);

        switch (prog)
        {
            case "dotnet":
                return sub switch
                {
                    "build" or "msbuild" or "publish" or "pack" or "rebuild" => new(CheckKinds.Build, "dotnet", CheckParserFamilies.Dotnet),
                    "test" or "vstest" => new(CheckKinds.Test, "dotnet", CheckParserFamilies.Dotnet),
                    "format" => new(CheckKinds.Lint, "dotnet-format", CheckParserFamilies.Dotnet),
                    _ => null,
                };
            case "msbuild":
                return new(CheckKinds.Build, "msbuild", CheckParserFamilies.Dotnet);
            case "tman":
                return sub switch
                {
                    "build" or "publish-win" => new(CheckKinds.Build, "tman", CheckParserFamilies.Dotnet),
                    "gate" or "test" or "testf" or "affected" or "security" => new(CheckKinds.Test, "tman", CheckParserFamilies.Dotnet | CheckParserFamilies.Js),
                    "vitest" => new(CheckKinds.Test, "vitest", CheckParserFamilies.Js),
                    "check" => new(CheckKinds.Lint, "svelte-check", CheckParserFamilies.Js),
                    _ => null,
                };
            case "cargo":
                return sub switch
                {
                    "build" or "check" or "b" or "c" => new(CheckKinds.Build, "cargo", CheckParserFamilies.Cargo),
                    "test" or "t" or "nextest" => new(CheckKinds.Test, "cargo", CheckParserFamilies.Cargo),
                    "clippy" => new(CheckKinds.Lint, "clippy", CheckParserFamilies.Cargo),
                    _ => null,
                };
            case "go":
                return sub switch
                {
                    "build" or "install" => new(CheckKinds.Build, "go", CheckParserFamilies.Go),
                    "test" => new(CheckKinds.Test, "go", CheckParserFamilies.Go),
                    "vet" => new(CheckKinds.Lint, "go-vet", CheckParserFamilies.Go),
                    _ => null,
                };
            case "golangci-lint" or "staticcheck":
                return new(CheckKinds.Lint, prog, CheckParserFamilies.Go | CheckParserFamilies.Generic);
            case "npm" or "pnpm" or "yarn" or "bun":
                return PackageScript(prog, rest, depth);
            case "npx" or "pnpx" or "bunx":
                return rest.Count > 0 ? RecognizeWords(StripFlags(rest), depth + 1) : null;
            case "vitest":
                return new(CheckKinds.Test, "vitest", CheckParserFamilies.Js);
            case "jest":
                return new(CheckKinds.Test, "jest", CheckParserFamilies.Js);
            case "mocha" or "playwright" when prog == "mocha" || sub == "test":
                return new(CheckKinds.Test, prog, CheckParserFamilies.Js);
            case "eslint":
                return new(CheckKinds.Lint, "eslint", CheckParserFamilies.Js);
            case "tsc" or "vue-tsc":
                return new(CheckKinds.Build, prog, CheckParserFamilies.Js);
            case "svelte-check":
                return new(CheckKinds.Lint, "svelte-check", CheckParserFamilies.Js);
            case "pytest" or "py.test":
                return new(CheckKinds.Test, "pytest", CheckParserFamilies.Python);
            case "python" or "python3" or "py" when rest.Count >= 2 && rest[0] == "-m":
                return RecognizeWords(rest.Skip(1).ToList(), depth + 1);
            case "uv" or "poetry" or "pipenv" when sub == "run":
                return RecognizeWords(rest.SkipWhile(w => w != "run").Skip(1).ToList(), depth + 1);
            case "ruff":
                return sub is null or "check" ? new(CheckKinds.Lint, "ruff", CheckParserFamilies.Python) : null;
            case "mypy" or "pyright" or "flake8" or "pylint":
                return new(CheckKinds.Lint, prog, CheckParserFamilies.Python | CheckParserFamilies.Generic);
            case "make" or "gmake" or "ninja":
                return sub is "test" or "check"
                    ? new(CheckKinds.Test, prog, CheckParserFamilies.All)
                    : sub is "lint" ? new(CheckKinds.Lint, prog, CheckParserFamilies.All)
                    : new(CheckKinds.Build, prog, CheckParserFamilies.All);
            case "cmake" when rest.Contains("--build"):
                return new(CheckKinds.Build, "cmake", CheckParserFamilies.Generic);
            case "ctest":
                return new(CheckKinds.Test, "ctest", CheckParserFamilies.Generic);
            case "gradle" or "gradlew" or "mvn" or "mvnw":
                return sub switch
                {
                    "test" or "check" => new(CheckKinds.Test, prog, CheckParserFamilies.Generic),
                    "build" or "assemble" or "compile" or "package" or "install" => new(CheckKinds.Build, prog, CheckParserFamilies.Generic),
                    _ => null,
                };
            default:
                return null;
        }
    }

    /// <summary><c>pnpm test</c>, <c>npm run lint</c>, <c>yarn build</c>, <c>pnpm exec vitest</c>.</summary>
    private static Recognition? PackageScript(string manager, List<string> rest, int depth)
    {
        var words = StripFlags(rest);
        if (words.Count == 0) return null;
        var first = words[0];
        if (first is "exec" or "dlx" or "x")
            return words.Count > 1 ? RecognizeWords(words.Skip(1).ToList(), depth + 1) : null;
        var script = first is "run" or "run-script" ? (words.Count > 1 ? words[1] : null) : first;
        if (script is null) return null;
        // `yarn vitest` / `pnpm vitest` run a binary of that name when no script shadows it.
        if (first is not "run" and not "run-script" && RecognizeWords([script, .. words.Skip(1)], depth + 1) is { } direct
            && script is "vitest" or "jest" or "eslint" or "tsc" or "svelte-check" or "playwright")
            return direct;
        var name = script.ToLowerInvariant();
        var kind = name switch
        {
            "test" or "t" or "tests" or "unit" or "e2e" or "coverage" => CheckKinds.Test,
            "lint" or "check" or "typecheck" or "type-check" or "check-types" or "format:check" => CheckKinds.Lint,
            "build" or "compile" => CheckKinds.Build,
            _ when name.StartsWith("test:", StringComparison.Ordinal) => CheckKinds.Test,
            _ when name.StartsWith("lint:", StringComparison.Ordinal) || name.StartsWith("check:", StringComparison.Ordinal) => CheckKinds.Lint,
            _ when name.StartsWith("build:", StringComparison.Ordinal) => CheckKinds.Build,
            _ => null,
        };
        return kind is null ? null : new(kind, manager + " " + Clip(script), CheckParserFamilies.Js);
    }

    private static string Clip(string s) => s.Length <= 40 ? s : s[..40];

    private static List<string> StripFlags(List<string> words)
    {
        var i = 0;
        while (i < words.Count && words[i].StartsWith('-')) i++;
        return words.Skip(i).ToList();
    }

    private static string? FirstNonFlag(List<string> words)
        => words.FirstOrDefault(w => !w.StartsWith('-'))?.ToLowerInvariant();

    private static bool IsAssignment(string word)
    {
        var eq = word.IndexOf('=');
        if (eq <= 0) return false;
        for (var k = 0; k < eq; k++)
            if (!(char.IsAsciiLetterOrDigit(word[k]) || word[k] == '_')) return false;
        return !char.IsAsciiDigit(word[0]);
    }

    /// <summary>The program's bare name: <c>C:\tools\dotnet.exe</c> → <c>dotnet</c>, <c>./node_modules/.bin/vitest</c> → <c>vitest</c>.</summary>
    internal static string ProgramName(string word)
    {
        var w = word.Trim('"', '\'');
        var slash = Math.Max(w.LastIndexOf('/'), w.LastIndexOf('\\'));
        if (slash >= 0) w = w[(slash + 1)..];
        foreach (var ext in (string[])[".exe", ".cmd", ".bat", ".ps1", ".sh"])
            if (w.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { w = w[..^ext.Length]; break; }
        return w.ToLowerInvariant();
    }

    /// <summary>Splits a command line on whitespace, keeping quoted groups. Bounded to <see cref="MaxWords"/>.</summary>
    internal static List<string> SplitCommandLine(string line)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';
        var any = false;
        foreach (var c in line)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
                continue;
            }
            if (c is '"' or '\'') { quote = c; any = true; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any) { words.Add(current.ToString()); current.Clear(); any = false; }
                if (words.Count >= MaxWords) return words;
                continue;
            }
            // A pipeline or a chain ends the first command: `dotnet test | tee log` is still dotnet test.
            if (c is '|' or ';' or '&' && quote == '\0') break;
            current.Append(c);
        }
        if (current.Length > 0 || any) words.Add(current.ToString());
        return words;
    }
}
