using System.Text.Json;

namespace BeagleTerm.Review;

/// <summary>
/// BeagleTerm as a reviewer of what an agent asks to do: clearly safe requests are allowed, everything else goes to the
/// user with the reason. Rules only — no model, no network, works offline.
///
/// <para>
/// <b>It is a filter on requests, not a sandbox.</b> It sees what an agent asks permission for and nothing else; an
/// agent does some things without asking (docs/features/acp-review.md). And an allowed command runs with all of the user's rights.
/// </para>
/// <para>
/// <b>Only the action itself is evidence.</b> Titles, descriptions, reasons and an agent's own review marks are text an
/// agent wrote, or a file or web page wrote through it. None of them is read here at all, so none can talk a verdict
/// towards allow.
/// </para>
/// <para>
/// <b>The project's own commands.</b> <c>npm test</c> runs whatever the project says, and the agent may have just
/// changed it. The choice: such a command is allowed while the files that DEFINE what it runs (package.json, Makefile,
/// project files, tool configs, scripts) are as they were in the last commit and the agent was not seen changing installed
/// packages in this chat; otherwise it is asked, naming the file. A package.json script's text is reviewed as well. Ordinary code the
/// agent just wrote IS run by an allowed test — asking for that would mean asking on every test run, which is the
/// prompt people learn to click through. The user is told so where they turn this on.
/// </para>
/// </summary>
public sealed class ActionReviewer
{
    private readonly IProjectProbe _probe;

    public ActionReviewer() : this(new ProjectProbe()) { }
    internal ActionReviewer(IProjectProbe probe) => _probe = probe;

    /// <summary>The project a chat in <paramref name="cwd"/> works in: what a standing answer is kept under. Null for none.</summary>
    public static string? ProjectOf(string cwd) => new ReviewPaths(cwd, ReviewShell.Posix).Root;

    public async Task<ReviewVerdict> ReviewAsync(ReviewRequest request, ReviewFacts facts, CancellationToken ct = default)
    {
        ReviewVerdict verdict;
        var paths = new ReviewPaths(facts.ChatCwd, facts.Shell);
        try { verdict = await DecideAsync(request, facts, paths, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ReviewVerdict.Unclear("BeagleTerm could not check it");
        }
        if (Fingerprint(request, paths) is not { } key) return verdict;
        verdict = verdict with { Fingerprint = key.Key, Subject = key.Subject };
        return facts.RuleFor?.Invoke(key.Key) switch
        {
            ReviewRuleAnswer.Allow => new ReviewVerdict(true, AlwaysAllowed, ReviewAskKind.None, key.Key, key.Subject, ByRule: true),
            ReviewRuleAnswer.Ask => new ReviewVerdict(false, "you asked to always be asked about this", ReviewAskKind.Risky, key.Key, key.Subject, ByRule: true),
            _ => verdict,
        };
    }

    /// <summary>
    /// The user's standing answer for a request and nothing else: what a level that asks about everything goes by. Not
    /// reviewed, so without an answer it says only what one would cover.
    /// </summary>
    public static ReviewVerdict Standing(ReviewRequest request, ReviewFacts facts)
    {
        var none = new ReviewVerdict(false, "", ReviewAskKind.None);
        if (Fingerprint(request, new ReviewPaths(facts.ChatCwd, facts.Shell)) is not { } key) return none;
        return facts.RuleFor?.Invoke(key.Key) == ReviewRuleAnswer.Allow
            ? new ReviewVerdict(true, AlwaysAllowed, ReviewAskKind.None, key.Key, key.Subject, ByRule: true)
            : none with { Fingerprint = key.Key, Subject = key.Subject };
    }

    private const string AlwaysAllowed = "you always allow this in this project";

    /// <summary>
    /// What a standing answer covers: exactly this command in exactly this folder, exactly these files, or one named
    /// tool with exactly these arguments. Null when the request was not fully read — an "always" for text nobody understood would be a blank cheque.
    /// </summary>
    private static (string Key, string Subject)? Fingerprint(ReviewRequest r, ReviewPaths paths)
    {
        if (r.Unreadable is not null || paths.Root is null) return null;
        if (r.Action == ReviewAction.Execute)
        {
            if (Line(r) is not { } line || paths.Locate(".", r.Cwd) is not { Problem: null, Real: { } dir }) return null;
            var where = paths.Relative(dir);
            return ($"run|{where}|{line}", where == "." ? line : $"{line} (in {where})");
        }
        // With its arguments, all of them on the card: another call of the same tool can do something else.
        if (r.Action == ReviewAction.Tool)
            return r is { ToolName: { Length: > 0 and <= 200 } tool, ToolInput: { Length: <= 500 } input } ? ($"tool|{tool}|{input}", $"the tool {tool} with {input}") : null;
        if (r.Paths.Count is 0 or > 5) return null;
        var found = r.Paths.Select(p => paths.Locate(p, r.Cwd).Real).ToList();
        if (found.Any(f => f is null)) return null;
        var verb = r.Action.ToString().ToLowerInvariant();
        return ($"{verb}|{string.Join('|', found)}", $"{verb} {string.Join(", ", found)}");
    }

    /// <summary>The command as one line when it could be read, whichever way the agent sent it.</summary>
    private static string? Line(ReviewRequest r)
    {
        if (r.CommandLine is { } line && CommandReader.Read(line, ReviewShell.Posix).Steps is not null) return line.Trim();
        if (r.CommandLine is { } win && CommandReader.Read(win, ReviewShell.Windows).Steps is not null) return win.Trim();
        return r.Argv is { Count: > 0 } argv ? JsonSerializer.Serialize(argv) : null;
    }

    private async Task<ReviewVerdict> DecideAsync(ReviewRequest r, ReviewFacts facts, ReviewPaths paths, CancellationToken ct)
    {
        if (r.Unreadable is { } why) return ReviewVerdict.Unclear(why);
        if (paths.Root is null) return ReviewVerdict.Unclear("this chat isn't working in a project folder, so nothing is known to be safe");
        switch (r.Action)
        {
            case ReviewAction.Read or ReviewAction.Search:
            {
                if (r.Paths.Count == 0) return ReviewVerdict.Unclear("it doesn't say which files it reads");
                foreach (var p in r.Paths)
                    if (Read(p, r.Cwd, paths, whole: r.Action == ReviewAction.Search) is { } ask) return ask;
                return ReviewVerdict.Allowed(r.Paths.Count == 1 ? "reads a file in the project" : "reads files in the project");
            }
            case ReviewAction.Edit:
            {
                if (r.Paths.Count == 0) return ReviewVerdict.Unclear("it doesn't say which files it changes");
                foreach (var p in r.Paths)
                    if (Write(p, r.Cwd, paths) is { } ask) return ask;
                return ReviewVerdict.Allowed(r.Paths.Count == 1 ? "edits a file in the project" : "edits files in the project");
            }
            case ReviewAction.Delete:
                return await DeleteAsync(r.Paths, r.Cwd, paths, ct).ConfigureAwait(false);
            case ReviewAction.Move:
                return ReviewVerdict.Risky("moves or renames files");
            case ReviewAction.Fetch:
                return ReviewVerdict.Risky("uses the network");
            case ReviewAction.Tool:
                return ReviewVerdict.Unclear("uses a tool BeagleTerm cannot check");
            case ReviewAction.Execute:
                return await ExecuteAsync(r, facts, paths, ct).ConfigureAwait(false);
            default:
                return ReviewVerdict.Unclear("BeagleTerm doesn't know what this does");
        }
    }

    // --- files --------------------------------------------------------------------------------------------------------

    private ReviewVerdict? Read(string raw, string cwd, ReviewPaths paths, bool whole = false, bool hidden = true)
    {
        var at = paths.Locate(raw, cwd);
        if (at.Problem is { } problem) return Outside(problem);
        var rel = paths.Relative(at.Real!);
        if (ReviewPaths.IsSecret(ReviewPaths.Last(raw)) || ReviewPaths.IsSecret(rel)) return ReviewVerdict.Risky("reads a file that may hold secrets");
        if (rel == ".git" || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) return ReviewVerdict.Unclear("reads git's own files, which can hold passwords");
        if (whole && Directory.Exists(at.Real))
            return _probe.HoldsSecrets(at.Real!, hidden) switch
            {
                false => null,
                true => ReviewVerdict.Risky("reads everything in a folder that has a file with secrets in it"),
                _ => ReviewVerdict.Unclear("reads a whole folder too big to check"),
            };
        return null;
    }

    private static ReviewVerdict? Write(string raw, string cwd, ReviewPaths paths) =>
        paths.WriteProblem(raw, cwd) is { } problem ? ReviewVerdict.Risky(problem) : null;

    private static bool Defines(string raw, string cwd, ReviewPaths paths) =>
        paths.Locate(raw, cwd) is { Problem: null, Real: { } real } && ReviewPaths.DefinesCommands(paths.Relative(real));

    private static ReviewVerdict Outside(string problem) => ReviewVerdict.Risky(problem);

    private async Task<ReviewVerdict> DeleteAsync(IReadOnlyList<string> targets, string cwd, ReviewPaths paths, CancellationToken ct)
    {
        if (targets.Count == 0) return ReviewVerdict.Unclear("it doesn't say what it deletes");
        var relative = new List<string>();
        foreach (var t in targets)
        {
            var at = paths.Locate(t, cwd);
            if (at.Problem is { } problem) return Outside(problem);
            var rel = paths.Relative(at.Real!);
            if (!ReviewPaths.IsBuildOutput(rel) || ReviewPaths.IsInstalled(rel) || ReviewPaths.IsControl(rel)) return ReviewVerdict.Risky("deletes files");
            relative.Add(rel);
        }
        return await _probe.AllIgnoredAsync(paths.Root!, relative, ct).ConfigureAwait(false)
            ? ReviewVerdict.Allowed("deletes build output")
            : ReviewVerdict.Risky("deletes files that git keeps or doesn't know about");
    }

    // --- commands -----------------------------------------------------------------------------------------------------

    private async Task<ReviewVerdict> ExecuteAsync(ReviewRequest r, ReviewFacts facts, ReviewPaths paths, CancellationToken ct)
    {
        IReadOnlyList<CommandStep> steps;
        if (r.Argv is { } argv)
        {
            if (argv.Count == 0 || argv.Any(a => a.Length == 0 || a.Any(char.IsControl) && !argv[0].EndsWith("sh", StringComparison.Ordinal)))
                return ReviewVerdict.Unclear("the command has unusual characters in it");
            steps = [new CommandStep(argv, [], [], "")];
        }
        else
        {
            var reading = CommandReader.Read(r.CommandLine ?? "", facts.Shell);
            if (reading.Steps is not { } read) return ReviewVerdict.Unclear(reading.Why!);
            steps = read;
        }
        return await StepsAsync(steps, r.Cwd, facts, paths, depth: 0, ct).ConfigureAwait(false);
    }

    private async Task<ReviewVerdict> StepsAsync(IReadOnlyList<CommandStep> steps, string cwd, ReviewFacts facts, ReviewPaths paths, int depth, CancellationToken ct)
    {
        var start = paths.Locate(".", cwd);
        if (start.Problem is { } cwdProblem) return Outside(cwdProblem);
        // Every step starts from the real folder: what looks upwards for the project's root would never meet it from a link.
        cwd = start.Real!;
        // After a `cd` every later step must run only if it worked, or where the rest runs is a guess.
        if (steps.Any(s => s.Argv[0] == "cd") && steps.Skip(1).Any(s => s.JoinedBy != "&&"))
            return ReviewVerdict.Unclear("it changes folder in a way BeagleTerm does not follow");

        // What the project's commands run is checked as the files are NOW; a line that writes files first would change that.
        if (steps.Any(s => s.Redirects.Any(r => r.Op is ">" or ">>" && r.Target != "/dev/null") || s.Argv[0] is "touch" or "mkdir")
            && steps.Any(s => CommandRules.Project(s.Argv, facts.Shell == ReviewShell.Windows) is not null))
            return ReviewVerdict.Unclear("it writes files and runs the project's code in one go");

        ReviewVerdict? unclear = null;
        string? reason = null;
        var strongest = -1;
        foreach (var step in steps)
        {
            ReviewVerdict v;
            if (step.Argv[0] == "cd")
            {
                if (step.Argv.Count != 2 || step.Argv[1] is "-" || step.Argv[1].StartsWith('-') || step.Redirects.Count > 0 || step.Env.Count > 0)
                    return ReviewVerdict.Unclear("it changes folder in a way BeagleTerm does not follow");
                var at = paths.LocateFolder(step.Argv[1], cwd);
                if (at.Problem is { } problem) return Outside(problem);
                if (!Directory.Exists(at.Real)) return ReviewVerdict.Unclear("it goes to a folder that isn't there yet");
                cwd = at.Real!;
                v = ReviewVerdict.Allowed("reads files in the project");
            }
            else v = await StepAsync(step, cwd, facts, paths, depth, ct).ConfigureAwait(false);

            // The whole line is as risky as its riskiest part, and a risky part is the reason worth reading.
            if (!v.Allow && v.Kind == ReviewAskKind.Risky) return v;
            if (!v.Allow) { unclear ??= v; continue; }
            var weight = v.Reason.Contains("deletes", StringComparison.Ordinal) ? 3 : v.Reason.StartsWith("reads", StringComparison.Ordinal) ? 0 : v.Reason.StartsWith("prints", StringComparison.Ordinal) ? 0 : v.Reason.StartsWith("looks", StringComparison.Ordinal) ? 1 : 2;
            if (weight > strongest) { strongest = weight; reason = v.Reason; }
        }
        return unclear ?? ReviewVerdict.Allowed(reason ?? "reads files in the project");
    }

    private async Task<ReviewVerdict> StepAsync(CommandStep step, string cwd, ReviewFacts facts, ReviewPaths paths, int depth, CancellationToken ct)
    {
        var windows = facts.Shell == ReviewShell.Windows;
        var w = step.Argv;

        // What the program itself is comes first: "asks for administrator rights" is a better reason than its variables.
        var riskOfProgram = CommandRules.Risk(w);

        foreach (var (name, _) in step.Env)
            if (!CommandRules.HarmlessVariable(name)) return ReviewVerdict.Unclear($"sets {CommandRules.Short(name)}, which can change what the command runs");
        foreach (var (op, target) in step.Redirects)
        {
            if (op == ">&" && target is "1" or "2") continue;
            if (op is ">" or ">>" && target == "/dev/null") continue;
            if (op == "<") { if (Read(target, cwd, paths) is { } ask) return ask; continue; }
            if (op is not (">" or ">>")) return ReviewVerdict.Unclear("redirects in a way BeagleTerm does not check");
            if (Write(target, cwd, paths) is { } write) return write;
            if (Defines(target, cwd, paths)) return ReviewVerdict.Unclear("changes a file that decides what the project's commands run");
        }

        if (Unwrap(w) is { } inner)
        {
            if (depth >= 2) return ReviewVerdict.Unclear("starts another shell");
            var reading = CommandReader.Read(inner, ReviewShell.Posix);
            return reading.Steps is { } steps ? await StepsAsync(steps, cwd, facts with { Shell = ReviewShell.Posix }, paths, depth + 1, ct).ConfigureAwait(false) : ReviewVerdict.Unclear(reading.Why!);
        }

        // cmd looks in the current folder before PATH: a git.bat the agent left there would be the "git" that runs.
        if (windows && w[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            && new[] { "", ".exe", ".cmd", ".bat", ".com", ".ps1" }.Any(x => File.Exists(Path.Combine(cwd, w[0] + x))))
            return ReviewVerdict.Unclear("there is a file with that program's name in the folder it runs in");

        // A program named by a path is a file somebody put there; only the build wrappers on the list are known.
        if (w[0].IndexOfAny(['/', '\\']) >= 0 && w[0] is not ("./gradlew" or "./mvnw"))
            return riskOfProgram is { } named ? ReviewVerdict.Risky(named) : ReviewVerdict.Unclear("runs a program from a file BeagleTerm cannot check");

        if (w[0] == "git") return Git(w, cwd, facts, paths);

        if (CommandRules.Project(w, windows) is { } run)
        {
            if (run.Problem is { } problem) return ReviewVerdict.Unclear(problem);
            foreach (var p in run.Paths)
            {
                if (Read(p, cwd, paths) is { } ask) return ask;
                if (CommandRules.IsProgramFile(p)) return ReviewVerdict.Unclear("runs a program from a file BeagleTerm cannot check");
            }
            if (w[0] == "npx" && !File.Exists(Path.Combine(paths.Root!, "node_modules", ".bin", w[1])) && !File.Exists(Path.Combine(cwd, "node_modules", ".bin", w[1])))
                return ReviewVerdict.Risky("may download and run a package");
            return await ProjectAsync(run, cwd, facts, paths, ct).ConfigureAwait(false);
        }

        if (w[0] is "rm" && !windows) return await RemoveAsync(w, cwd, paths, ct).ConfigureAwait(false);
        if (w[0] is "mkdir" or "touch" && !windows) return Make(w, cwd, paths);
        if (w[0] == "find" && !windows) return Find(w, cwd, paths);

        var readers = windows ? CommandRules.WindowsReaders : CommandRules.Readers;
        if (readers.TryGetValue(w[0], out var reader)) return ReadWith(reader, step, cwd, paths);

        // `node --version`, and nothing else on the line.
        if (w.Count == 2 && w[1] is "--version" or "-V" && riskOfProgram is null or "runs a script BeagleTerm cannot check" && w[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return w[0] is "node" or "python" or "python3" or "dotnet" or "cargo" or "go" or "rustc" or "npm" or "pnpm" or "yarn" or "java" or "ruby"
                ? ReviewVerdict.Allowed("looks up a version") : ReviewVerdict.Unclear($"BeagleTerm doesn't know what {CommandRules.Short(w[0])} does");

        return riskOfProgram is { } risk ? ReviewVerdict.Risky(risk) : ReviewVerdict.Unclear($"BeagleTerm doesn't know what {CommandRules.Short(w[0])} does");
    }

    /// <summary><c>bash -c '…'</c> / <c>sh -lc '…'</c> and nothing more: what it runs is in the text, so it is read too.</summary>
    private static string? Unwrap(IReadOnlyList<string> w) =>
        w is ["bash" or "sh" or "/bin/bash" or "/usr/bin/bash" or "/bin/sh" or "/usr/bin/sh", "-c" or "-lc", var line] ? line : null;

    private ReviewVerdict ReadWith(CommandRules.Reader reader, CommandStep step, string cwd, ReviewPaths paths)
    {
        var w = step.Argv;
        var operands = new List<string>();
        var recursive = w[0].Equals("rg", StringComparison.OrdinalIgnoreCase);
        var literal = false;
        for (var i = 1; i < w.Count; i++)
        {
            var a = w[i];
            if (literal || a.Length < 2 || a[0] != '-') { if (a == "-") return ReviewVerdict.Unclear("reads what another command gives it"); operands.Add(a); continue; }
            if (a == "--") { literal = true; continue; }
            if (reader.Operands == CommandRules.Operands.Text) { if (a.Length == 2 && reader.Short.Contains(a[1])) continue; operands.Add(a); continue; }
            var eq = a.IndexOf('=');
            var name = eq > 0 ? a[..eq] : a;
            var fold = OperatingSystemFold(reader, name);
            if (reader.Recursive.Split(' ').Contains(name)) recursive = true;
            if (reader.Long.Contains(fold)) continue;
            if (reader.Valued.Contains(fold)) { if (eq < 0) i++; continue; }
            if (a[1] != '-' && a.Length > 2 && reader.Valued.Contains(a[..2])) continue;      // -n5, -A3
            if (reader.Numbers && a.Skip(1).All(char.IsAsciiDigit)) continue;
            if (a[1] != '-' && a.Skip(1).All(ch => reader.Short.Contains(ch)))
            {
                if (reader.Recursive.StartsWith('r') && a.Contains('r')) recursive = true;
                continue;
            }
            return ReviewVerdict.Unclear($"uses an option BeagleTerm doesn't check ({CommandRules.Short(a)})");
        }
        if (reader.Operands == CommandRules.Operands.None)
            return operands.Count == 0 ? ReviewVerdict.Allowed("reads files in the project") : ReviewVerdict.Unclear("is used in a way BeagleTerm does not check");
        if (reader.Operands == CommandRules.Operands.Text) return ReviewVerdict.Allowed(step.Redirects.Any(r => r.Op is ">" or ">>" && r.Target != "/dev/null") ? "writes a file in the project" : "prints text");
        if (reader.Operands == CommandRules.Operands.PatternThenPaths && !w.Contains("--files") && operands.Count > 0) operands.RemoveAt(0);
        // No path: the folder it runs in for a recursive search, else what is piped in.
        if (operands.Count == 0 && (recursive || w[0].Equals("get-childitem", StringComparison.OrdinalIgnoreCase))) operands.Add(".");
        foreach (var o in operands)
            // rg skips hidden files unless a glob names them, and the options that turn that off are not on the list.
            if (Read(o, cwd, paths, whole: recursive, hidden: w[0] != "rg" || w.Any(a => a.StartsWith("-g", StringComparison.Ordinal) || a.StartsWith("--glob", StringComparison.Ordinal))) is { } ask) return ask;
        return ReviewVerdict.Allowed("reads files in the project");
    }

    private static string OperatingSystemFold(CommandRules.Reader reader, string name) =>
        reader.Long.Concat(reader.Valued).Any(o => o.StartsWith('-') && o.Length > 2 && o[1] != '-') ? name.ToLowerInvariant() : name;

    private ReviewVerdict Find(IReadOnlyList<string> w, string cwd, ReviewPaths paths)
    {
        var i = 1;
        for (; i < w.Count && w[i].Length > 0 && w[i][0] != '-'; i++)
            if (Read(w[i], cwd, paths) is { } ask) return ask;
        for (; i < w.Count; i++)
            switch (w[i])
            {
                case "-name" or "-iname" or "-path" or "-ipath" or "-type" or "-maxdepth" or "-mindepth" or "-size" or "-mtime" or "-mmin": i++; break;
                case "-not" or "-o" or "-a" or "-print" or "-print0" or "-empty" or "-prune": break;
                case "-delete": return ReviewVerdict.Risky("deletes files");
                case "-exec" or "-execdir" or "-ok" or "-okdir": return ReviewVerdict.Risky("runs another command BeagleTerm cannot check");
                default: return ReviewVerdict.Unclear($"uses an option BeagleTerm doesn't check ({CommandRules.Short(w[i])})");
            }
        return ReviewVerdict.Allowed("reads files in the project");
    }

    private static ReviewVerdict Make(IReadOnlyList<string> w, string cwd, ReviewPaths paths)
    {
        var any = false;
        foreach (var a in w.Skip(1))
        {
            if (a is "-p" && w[0] == "mkdir") continue;
            if (a.Length == 0 || a[0] == '-') return ReviewVerdict.Unclear($"uses an option BeagleTerm doesn't check ({CommandRules.Short(a)})");
            if (Write(a, cwd, paths) is { } ask) return ask;
            if (Defines(a, cwd, paths)) return ReviewVerdict.Unclear("changes a file that decides what the project's commands run");
            any = true;
        }
        return any ? ReviewVerdict.Allowed("adds files to the project") : ReviewVerdict.Unclear("is used in a way BeagleTerm does not check");
    }

    private async Task<ReviewVerdict> RemoveAsync(IReadOnlyList<string> w, string cwd, ReviewPaths paths, CancellationToken ct)
    {
        var targets = new List<string>();
        foreach (var a in w.Skip(1))
        {
            if (a is "-r" or "-f" or "-rf" or "-fr" or "-R" or "-v" or "--") continue;
            if (a.Length == 0 || a[0] == '-') return ReviewVerdict.Risky("deletes files");
            targets.Add(a);
        }
        return await DeleteAsync(targets, cwd, paths, ct).ConfigureAwait(false);
    }

    private ReviewVerdict Git(IReadOnlyList<string> w, string cwd, ReviewFacts facts, ReviewPaths paths)
    {
        var i = 1;
        var at = cwd;
        for (; i < w.Count && w[i].StartsWith('-'); i++)
        {
            if (w[i] == "--no-pager") continue;
            if (w[i] == "-C" && i + 1 < w.Count)
            {
                var dir = paths.LocateFolder(w[++i], at);
                if (dir.Problem is { } problem) return Outside(problem);
                at = dir.Real!;
                continue;
            }
            return ReviewVerdict.Unclear($"uses a git option BeagleTerm doesn't check ({CommandRules.Short(w[i])})");
        }
        if (i >= w.Count) return ReviewVerdict.Unclear("is used in a way BeagleTerm does not check");
        var sub = w[i];
        var args = w.Skip(i + 1).ToList();
        // A repository inside this one has its own config, which can name programs git starts. A bare one needs no .git.
        for (var dir = at; dir is not null && !ReviewPaths.Same(dir, paths.Root!); dir = Path.GetDirectoryName(dir))
            if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")) || (File.Exists(Path.Combine(dir, "HEAD")) && Directory.Exists(Path.Combine(dir, "objects"))))
                return ReviewVerdict.Unclear("it works on another git repository inside the project");
        if (!CommandRules.GitReads.Contains(sub)) return ReviewVerdict.Risky(CommandRules.GitRisk(sub, args));
        if (CommandRules.GitProblem(sub, args, out var operands) is { } gitProblem)
            return gitProblem.Contains("option", StringComparison.Ordinal) ? ReviewVerdict.Unclear(gitProblem) : ReviewVerdict.Risky(gitProblem);
        foreach (var o in operands)
            if (Read(o, at, paths) is { } ask) return ask;
        // Git's own config names programs a plain `git diff` starts.
        if (Touched(facts, paths, rel => rel.Split('/').Any(s => s is ".git" or ".gitattributes" or ".gitmodules")) is { } touched)
            return ReviewVerdict.Risky($"the agent changed {touched} in this chat, which decides what git runs");
        return ReviewVerdict.Allowed("looks at the project's git history");
    }

    private async Task<ReviewVerdict> ProjectAsync(CommandRules.ProjectRun run, string cwd, ReviewFacts facts, ReviewPaths paths, CancellationToken ct)
    {
        if (facts.EditedByAgent is null) return ReviewVerdict.Unclear("the agent changed more files than BeagleTerm can keep track of");
        // An edit that was allowed may not have landed yet, and git says nothing of an ignored file.
        if (Touched(facts, paths, rel => ReviewPaths.DefinesCommands(rel) && !ReviewPaths.IsInstalled(rel)) is { } defined)
            return ReviewVerdict.Unclear($"the agent changed {CommandRules.Short(defined)} in this chat, so this may run something new");
        if (await _probe.ChangedFilesAsync(paths.Root!, ct).ConfigureAwait(false) is not { } changed)
            return ReviewVerdict.Unclear("it runs the project's own code, and there is no commit to compare that with");
        if (changed.FirstOrDefault(ReviewPaths.DefinesCommands) is { } file)
            return ReviewVerdict.Unclear($"{CommandRules.Short(file)} changed since the last commit, so this may run something new");
        // Installed packages are ignored by git, so only what the agent was seen to do says anything about them.
        if (Touched(facts, paths, ReviewPaths.IsInstalled) is { } package)
            return ReviewVerdict.Risky($"the agent changed {CommandRules.Short(package)} in this chat, which this runs");
        if (run.Script is { } script && Script(script, cwd, facts, paths) is { } ask) return ask;
        return ReviewVerdict.Allowed(run.What);
    }

    /// <summary>The text of a package.json script, and of the <c>pre</c>/<c>post</c> ones that run with it.</summary>
    private ReviewVerdict? Script(string name, string cwd, ReviewFacts facts, ReviewPaths paths)
    {
        string? text = null;
        for (var dir = cwd; ; dir = Path.GetDirectoryName(dir)!)
        {
            if ((text = _probe.ReadSmall(Path.Combine(dir, "package.json"))) is not null || dir is null || ReviewPaths.Same(dir, paths.Root!)) break;
        }
        if (text is null) return ReviewVerdict.Unclear("there is no package.json BeagleTerm can read");
        JsonElement scripts;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("scripts", out var s) || s.ValueKind != JsonValueKind.Object) return ReviewVerdict.Unclear($"package.json has no script called {CommandRules.Short(name)}");
            scripts = s.Clone();
        }
        catch (JsonException) { return ReviewVerdict.Unclear("there is no package.json BeagleTerm can read"); }
        if (!scripts.TryGetProperty(name, out _)) return ReviewVerdict.Unclear($"package.json has no script called {CommandRules.Short(name)}");
        foreach (var each in new[] { "pre" + name, name, "post" + name })
        {
            if (!scripts.TryGetProperty(each, out var body) || body.ValueKind != JsonValueKind.String) continue;
            // The committed script is the project's own, so what the reviewer merely does not know is accepted. What is
            // on the ask list is not: `"test": "npm run build && npm publish"` is a publish whoever wrote it.
            if (RiskIn(body.GetString()!) is { } risk) return ReviewVerdict.Risky($"its {CommandRules.Short(each)} script {risk}");
        }
        return null;
    }

    private static string? RiskIn(string script)
    {
        // Looser than CommandReader on purpose: it looks for risk in text it does not need to understand fully.
        foreach (var part in script.Split(['&', '|', ';', '\n', '(', ')', '`', '$'], StringSplitOptions.RemoveEmptyEntries))
        {
            var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim('"', '\'')).Where(x => x.Length > 0).ToList();
            while (words.Count > 0 && words[0].Contains('=')) words.RemoveAt(0);
            if (words.Count == 0) continue;
            if (CommandRules.Name(words[0]) == "git" && words.Count > 1 && words[1] is "push" or "commit" or "tag" or "reset" or "clean") return CommandRules.GitRisk(words[1], words);
            // Running a script file or clearing old output is what build and test scripts are made of.
            if (CommandRules.Risk(words) is { } risk and not ("runs a script BeagleTerm cannot check" or "deletes files" or "may download and run a package" or "starts another shell" or "changes file permissions" or "moves or renames files")) return risk;
        }
        return null;
    }

    private static string? Touched(ReviewFacts facts, ReviewPaths paths, Func<string, bool> which)
    {
        foreach (var file in facts.EditedByAgent ?? [])
            // One that cannot be placed may be any file, so it counts as the kind asked about.
            if (paths.Locate(file, facts.ChatCwd) is { Real: null }) return file;
            else if (paths.Locate(file, facts.ChatCwd) is { Problem: null, Real: { } real } && paths.Relative(real) is var rel && which(rel)) return rel;
        return null;
    }
}
