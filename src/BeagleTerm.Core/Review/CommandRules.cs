using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.Review;

/// <summary>
/// The short list of programs the reviewer knows, and exactly how much of each. Everything is an allow list: a program,
/// a sub-command or an option that is not here is a question, so a new or unusual one can only ever ask too much.
/// docs/features/acp-review.md shows this list to users; keep the two together.
/// </summary>
internal static partial class CommandRules
{
    internal enum Operands { None, Text, Paths, PatternThenPaths }

    /// <param name="Short">Single-letter options that take no value (may be bundled: <c>-la</c>).</param>
    /// <param name="Long">Long options that take no value, or whose <c>=value</c> is harmless text.</param>
    /// <param name="Valued">Options whose next word, or <c>=value</c>, is harmless text (a number, a pattern).</param>
    internal sealed record Reader(string Short, string[] Long, string[] Valued, Operands Operands, string Recursive = "")
    {
        /// <summary><c>-20</c> is a count (head, tail, git log).</summary>
        public bool Numbers { get; init; }
        public bool NeedsRecursiveFlag { get; init; }
    }

    private static Reader R(string shorts, string longs, string valued, Operands o, string recursive = "") =>
        new(shorts, Split(longs), Split(valued), o, recursive);

    private static string[] Split(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Programs that only read, with what they may be given. Their paths are checked one by one.</summary>
    internal static readonly Dictionary<string, Reader> Readers = new(StringComparer.Ordinal)
    {
        ["ls"] = R("lahrtRS1dFiApsGh", "--all --almost-all --human-readable --recursive --reverse --color", "", Operands.Paths),
        ["pwd"] = R("LP", "", "", Operands.None),
        ["cat"] = R("nbsAET", "--number", "", Operands.Paths),
        ["head"] = R("qv", "--quiet", "-n -c --lines --bytes", Operands.Paths) with { Numbers = true },
        ["tail"] = R("qv", "--quiet", "-n -c --lines --bytes", Operands.Paths) with { Numbers = true },
        ["wc"] = R("lwcmL", "--lines --words --bytes --chars", "", Operands.Paths),
        ["nl"] = R("", "", "-b -w", Operands.Paths),
        ["stat"] = R("Lt", "", "-c --format", Operands.Paths),
        ["file"] = R("bi", "--brief --mime-type", "", Operands.Paths),
        ["du"] = R("shack", "--summarize --human-readable", "-d --max-depth", Operands.Paths),
        ["cut"] = R("s", "", "-d -f -c", Operands.Paths),
        ["sort"] = R("rnufbVh", "--reverse --numeric-sort --unique", "-k -t", Operands.Paths),
        ["grep"] = R("inrlLcvowxEFhHsIaqP", "--ignore-case --line-number --recursive --files-with-matches --count --invert-match --word-regexp --only-matching --fixed-strings --extended-regexp --color --no-messages",
            "-A -B -C -m --include --exclude --exclude-dir --max-count --context --after-context --before-context", Operands.PatternThenPaths, "r --recursive"),
        ["rg"] = R("inlcvowxFSsUNHIq", "--ignore-case --line-number --files-with-matches --count --invert-match --word-regexp --only-matching --fixed-strings --smart-case --files --no-heading --heading --json --color --multiline --stats",
            "-A -B -C -m -g -t -T --glob --type --max-count --context --max-depth --sort", Operands.PatternThenPaths),
        ["diff"] = R("uqwbBir", "--unified --brief --color", "-U", Operands.Paths, "r"),
        ["cmp"] = R("s", "--silent", "", Operands.Paths),
        ["basename"] = R("", "", "", Operands.Text),
        ["dirname"] = R("", "", "", Operands.Text),
        ["realpath"] = R("", "", "", Operands.Paths),
        ["readlink"] = R("fe", "", "", Operands.Paths),
        ["echo"] = R("ne", "", "", Operands.Text),
        ["true"] = R("", "", "", Operands.None),
        ["false"] = R("", "", "", Operands.None),
        ["which"] = R("a", "", "", Operands.Text),
        ["md5sum"] = R("", "", "", Operands.Paths),
        ["sha256sum"] = R("", "", "", Operands.Paths),
        ["tree"] = R("ad", "", "-L -I", Operands.Paths),
    };

    /// <summary>The same on Windows, where a name means a cmdlet, an alias or a cmd built-in that all only read.</summary>
    internal static readonly Dictionary<string, Reader> WindowsReaders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dir"] = R("", "", "", Operands.Paths), ["ls"] = R("", "", "", Operands.Paths),
        ["type"] = R("", "", "", Operands.Paths), ["cat"] = R("", "", "", Operands.Paths),
        ["pwd"] = R("", "", "", Operands.None), ["echo"] = R("", "", "", Operands.Text),
        ["get-location"] = R("", "", "", Operands.None),
        ["get-childitem"] = R("", "-recurse -file -directory -name", "-depth -filter", Operands.Paths),
        ["get-content"] = R("", "-raw", "-totalcount -tail", Operands.Paths),
        ["test-path"] = R("", "", "", Operands.Paths),
        ["rg"] = Readers["rg"],
    };

    /// <summary>Git commands that only read, and the options that keep them that way.</summary>
    internal static readonly HashSet<string> GitReads = new(StringComparer.Ordinal)
    {
        "status", "diff", "log", "show", "blame", "rev-parse", "ls-files", "ls-tree", "describe", "shortlog", "merge-base", "rev-list",
        "show-ref", "name-rev", "grep", "branch", "tag", "remote", "stash", "worktree", "cat-file", "count-objects",
    };

    private static readonly HashSet<string> GitFlags = [.. Split(
        "-s --short -b --branch --porcelain -z -p --patch -u -w -b --stat --numstat --shortstat --name-only --name-status --summary --cached --staged " +
        "--oneline --graph --all --decorate --no-decorate --no-color --color --no-pager --no-patch --follow --reverse --merges --no-merges --first-parent " +
        "--abbrev-commit --abbrev-ref --show-toplevel --is-inside-work-tree --show-current --list -l -a -r -v -vv --verify -q --quiet --tags --always --dirty --long " +
        "--others --exclude-standard --modified --deleted --untracked-files --ignored --ignore-all-space --ignore-space-change --word-diff --minimal " +
        "-i -n -E -F -c --count -t --porcelain=v1 --porcelain=v2 --no-ext-diff --no-textconv --check --exit-code --left-right --cherry-pick --heads --symbolic-full-name --name-only")];

    private static readonly HashSet<string> GitValued = [.. Split(
        "--format --pretty --since --until --after --before --author --grep -L -U --unified --date --max-count -n -S -G --diff-filter --sort --contains --merged --no-merged --points-at --skip --abbrev --relative")];

    /// <summary>What a git command line does, or null when it is not on the read-only list.</summary>
    internal static string? GitProblem(string sub, IReadOnlyList<string> args, out List<string> paths)
    {
        paths = [];
        var literal = false;
        var operands = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (!literal && a == "--") { literal = true; continue; }
            if (!literal && a.Length > 1 && a[0] == '-')
            {
                if (a.Skip(1).All(char.IsAsciiDigit)) continue;
                var eq = a.IndexOf('=');
                var name = eq > 0 ? a[..eq] : a;
                if (GitValued.Contains(name) && !GitFlags.Contains(a)) { if (eq < 0) i++; continue; }
                // `git log -5`, `-U3`: the attached form of a short valued option.
                if (GitFlags.Contains(a) || (eq > 0 && GitFlags.Contains(name))) { if (a == "-n" && sub is "log" or "shortlog" or "rev-list") i++; continue; }
                if (a.Length > 2 && a[1] != '-' && GitValued.Contains(a[..2])) continue;
                if (a.Length > 2 && a[1] != '-' && a.Skip(1).All(ch => GitFlags.Contains("-" + ch))) continue;
                return $"uses a git option BeagleTerm doesn't check ({Short(a)})";
            }
            operands.Add(a);
        }
        switch (sub)
        {
            // With a name these make, move or delete one; alone they list.
            case "branch" or "tag" when operands.Count > 0 && !args.Any(a => a is "--list" or "-l" || a.StartsWith("--contains", StringComparison.Ordinal) || a.StartsWith("--merged", StringComparison.Ordinal)):
                return $"creates or changes a git {sub}";
            case "remote" when operands.Count > 0: return "looks at or changes git remotes";
            case "stash" when operands is not ["list"] and not ["show", ..]: return "changes the git stash";
            case "worktree" when operands is not ["list"]: return "changes git worktrees";
            case "blame" or "grep": break;
        }
        // An operand may be a revision or a path; whichever it is, it must not be a path that leads away or to a secret.
        foreach (var o in sub is "stash" or "worktree" ? [] : operands)
        {
            var afterColon = o.LastIndexOf(':') is >= 0 and var c ? o[(c + 1)..] : o;
            if (ReviewPaths.IsSecret(afterColon)) return "reads a file that may hold secrets";
            if (sub == "grep" && ReferenceEquals(o, operands[0])) continue;
            if (o.Contains("..", StringComparison.Ordinal) && !o.Contains('/') && !o.Contains('\\')) continue;   // main..HEAD
            paths.Add(afterColon.Length > 0 ? afterColon : ".");
        }
        return null;
    }

    // --- build, test and lint: they run the project's own code ----------------------------------------------------------

    private static readonly HashSet<string> RunFlags = [.. Split(
        "-q -v -vv -x -s --fix --quiet --silent --verbose --run --ci --coverage --watch=false --watchAll=false --no-watch --no-coverage --bail --passWithNoTests " +
        "--no-build --no-restore --nologo --release --all --workspace --workspaces --all-targets --all-features --locked --offline --check --noEmit --pretty --no-cache " +
        "-race -count=1 -short -l -i --runInBand --no-color --if-present --ignore-scripts --verify-no-changes --no-incremental --tb=short --lf --ff --no-daemon --stacktrace")];

    private static readonly HashSet<string> RunValued = [.. Split(
        "-c --configuration -t --testNamePattern -k --filter -m --maxWorkers --max-warnings --reporter --verbosity -f --framework --ext -run -j --jobs --maxfail --package --test --bin --timeout --grep")];

    [GeneratedRegex(@"^(test|tests|unit|e2e|build|compile|lint|check|typecheck|type-check|tsc|types|format|fmt|prettier|eslint|vitest|jest|svelte-check|verify)([:_.\-][a-z0-9:_.\-]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptName();
    [GeneratedRegex(@"deploy|publish|release|push|upload|prod|install|migrat|seed|clean|reset|delete|remote|docker|live", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptNameRisk();

    internal static bool IsCheckScript(string name) => ScriptName().IsMatch(name) && !ScriptNameRisk().IsMatch(name);

    /// <param name="Script">A package.json script the command runs, whose text is reviewed too.</param>
    internal sealed record ProjectRun(string What, string? Problem, string? Script, IReadOnlyList<string> Paths);

    private static readonly string[] NodeChecks = ["jest", "vitest", "tsc", "eslint", "prettier", "svelte-check", "mocha", "biome"];

    /// <summary>Whether the words are a build, test or lint run the list knows. Null: not one at all.</summary>
    internal static ProjectRun? Project(IReadOnlyList<string> w, bool windows)
    {
        var program = w[0];
        var rest = w.Skip(1).ToList();
        ProjectRun Run(string what, IEnumerable<string> args, string? script = null)
        {
            var paths = new List<string>();
            return new ProjectRun(what, RunArgs(args.ToList(), paths), script, paths);
        }
        static string What(string name) => name.Contains("test", StringComparison.OrdinalIgnoreCase) || name is "unit" or "e2e" or "jest" or "vitest" or "mocha" ? "runs the project's tests"
            : name.StartsWith("build", StringComparison.OrdinalIgnoreCase) || name is "compile" ? "builds the project" : "checks the project's code";

        switch (program)
        {
            case "npm" or "pnpm" or "yarn" or "bun":
            {
                if (rest.Count == 0) return null;
                var sub = rest[0];
                if (sub is "t" or "test") return program == "bun" ? Run("runs the project's tests", rest.Skip(1)) : Run("runs the project's tests", rest.Skip(1), "test");
                if (sub is "run" or "run-script" && rest.Count > 1 && IsCheckScript(rest[1])) return Run(What(rest[1]), rest.Skip(2), rest[1]);
                if (program is "pnpm" or "yarn" && IsCheckScript(sub) && !NodeChecks.Contains(sub)) return Run(What(sub), rest.Skip(1), sub);
                return null;
            }
            case "npx" when rest.Count > 0 && NodeChecks.Contains(rest[0]):
                return NodeTool(rest[0], rest.Skip(1).ToList(), Run, What);
            case "jest" or "vitest" or "tsc" or "eslint" or "prettier" or "svelte-check" or "mocha":
                return NodeTool(program, rest, Run, What);
            case "dotnet" when rest.Count > 0 && rest[0] is "build" or "test" or "format":
                return Run(rest[0] switch { "build" => "builds the project", "test" => "runs the project's tests", _ => "formats the project's code" }, rest.Skip(1));
            case "cargo" when rest.Count > 0 && rest[0] is "build" or "test" or "check" or "clippy" or "fmt":
                return Run(rest[0] switch { "build" => "builds the project", "test" => "runs the project's tests", _ => "checks the project's code" }, rest.Skip(1));
            case "go" when rest.Count > 0 && rest[0] is "build" or "test" or "vet":
                // `./...` is every package, not a wildcard the shell expands.
                return Run(rest[0] switch { "build" => "builds the project", "test" => "runs the project's tests", _ => "checks the project's code" }, rest.Skip(1).Select(a => a is "./..." or "..." ? "." : a));
            case "pytest":
                return Run("runs the project's tests", rest);
            case "python" or "python3" when rest is ["-m", "pytest" or "unittest", ..]:
                return Run("runs the project's tests", rest.Skip(2));
            case "ruff" when rest.Count > 0 && rest[0] is "check":
                return Run("checks the project's code", rest.Skip(1));
            case "mypy":
                return Run("checks the project's code", rest);
            case "make" when rest.Count > 0 && rest.All(IsCheckScript):
                return new ProjectRun(What(rest[0]), null, null, []);
            case "mvn" or "./mvnw" or "gradle" or "./gradlew" when rest.Count > 0:
            {
                var tasks = rest.Where(a => a[0] != '-').ToList();
                if (tasks.Count == 0 || !tasks.All(t => t is "test" or "build" or "check" or "compile" or "verify")) return null;
                return Run(What(tasks[0]), rest.Where(a => a[0] == '-'));
            }
            default:
                return null;
        }
    }

    private static ProjectRun NodeTool(string tool, List<string> args, Func<string, IEnumerable<string>, string?, ProjectRun> run, Func<string, string> what)
    {
        if (tool == "vitest" && args is ["run", ..]) args = args.Skip(1).ToList();
        return run(what(tool), args.Select(a => a is "--write" && tool == "prettier" ? "--check" : a), null);
    }

    private static string? RunArgs(List<string> args, List<string> paths)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") continue;
            if (a.Length == 0) return "passes an empty argument";
            if (a[0] != '-' && a[0] != '/') { paths.Add(a); continue; }
            if (a[0] == '/') { paths.Add(a); continue; }
            var eq = a.IndexOf('=');
            var name = eq > 0 ? a[..eq] : a;
            if (RunFlags.Contains(a)) continue;
            if (RunValued.Contains(name))
            {
                var value = eq > 0 ? a[(eq + 1)..] : i + 1 < args.Count ? args[++i] : "";
                // Elsewhere -c names a config file, which is code the tool runs.
                if (name is "-c" or "--configuration" && value.ToLowerInvariant() is not ("debug" or "release")) return $"passes a file to {Short(name)}";
                // The value is a name or a pattern. One that looks like a path could be a config file or a plugin to load.
                if (value.Length > 0 && (value[0] is '/' or '\\' or '.' or '~' || value.Contains("://", StringComparison.Ordinal) || value.Contains("..", StringComparison.Ordinal)))
                    return $"passes a file to {Short(name)}";
                continue;
            }
            return $"uses an option BeagleTerm doesn't check ({Short(a)})";
        }
        return null;
    }

    // --- the "ask the user" list, in words ------------------------------------------------------------------------------

    /// <summary>Why a program is on the ask-the-user list, or null when the reviewer simply does not know it.</summary>
    internal static string? Risk(IReadOnlyList<string> w)
    {
        var program = Name(w[0]);
        var sub = w.Skip(1).FirstOrDefault(a => a.Length > 0 && a[0] is not '-' and not '/') ?? "";
        switch (program)
        {
            case "sudo" or "su" or "doas" or "runas" or "pkexec" or "gsudo": return "asks for administrator rights";
            case "rm" or "rmdir" or "del" or "erase" or "rd" or "remove-item" or "ri" or "shred" or "unlink" or "truncate": return "deletes files";
            case "mv" or "move" or "move-item" or "ren" or "rename" or "rename-item": return "moves or renames files";
            case "curl" or "wget" or "nc" or "ncat" or "netcat" or "telnet" or "ftp" or "http" or "invoke-webrequest" or "iwr" or "invoke-restmethod" or "irm" or "certutil" or "bitsadmin" or "start-bitstransfer" or "aria2c" or "socat":
                return "uses the network";
            case "ssh" or "scp" or "sftp" or "rsync" or "mosh" or "wsl" or "enter-pssession" or "invoke-command" or "icm" or "psexec" or "winrm": return "reaches another computer";
            case "npm" or "pnpm" or "yarn" or "bun" when sub is "publish" or "unpublish" or "deprecate" or "version" or "login" or "token" or "owner": return "publishes the project";
            case "npm" or "pnpm" or "yarn" or "bun" when sub is "install" or "i" or "ci" or "add" or "update" or "up" or "upgrade" or "remove" or "uninstall" or "link" or "dlx" or "x" or "exec" or "create" or "init" or "rebuild": return "installs or runs downloaded packages";
            case "npx" or "bunx" or "uvx" or "pipx": return "may download and run a package";
            case "pip" or "pip3" or "uv" or "poetry" or "conda" or "gem" or "bundle" or "composer" or "apt" or "apt-get" or "dnf" or "yum" or "pacman" or "apk" or "brew" or "winget" or "choco" or "scoop" or "snap" or "nuget": return "installs software";
            case "cargo" when sub is "publish" or "login" or "yank": return "publishes the project";
            case "cargo" or "go" when sub is "install" or "get" or "add" or "update": return "installs software";
            case "dotnet" when sub is "publish" or "nuget" or "tool" or "add" or "workload" or "restore": return "publishes or installs packages";
            case "docker" or "podman" or "kubectl" or "helm" or "terraform" or "tofu" or "pulumi" or "ansible" or "ansible-playbook" or "vagrant": return "changes containers or infrastructure";
            case "aws" or "gcloud" or "gsutil" or "az" or "doctl" or "heroku" or "vercel" or "netlify" or "flyctl" or "fly" or "wrangler" or "firebase" or "gh" or "glab" or "supabase": return "acts on an online account";
            case "kill" or "pkill" or "killall" or "taskkill" or "stop-process" or "spps": return "stops running programs";
            case "systemctl" or "service" or "launchctl" or "crontab" or "at" or "schtasks" or "reg" or "regedit" or "netsh" or "sc" or "setx" or "defaults" or "sysctl" or "mount" or "umount" or "iptables" or "ufw" or "passwd" or "useradd" or "usermod" or "shutdown" or "reboot" or "bcdedit" or "dd" or "mkfs" or "fdisk" or "diskpart" or "format" or "set-executionpolicy" or "set-itemproperty" or "new-service":
                return "changes system settings";
            case "chmod" or "chown" or "chgrp" or "icacls" or "takeown" or "attrib" or "set-acl": return "changes file permissions";
            case "env" or "printenv" or "set" or "export" or "gpg" or "pass" or "op" or "security" or "keytool" or "vault" or "secret-tool" or CliTool.Name or CliTool.LegacyName: return "may read or change secrets or settings";
            case "eval" or "source" or "." or "exec" or "xargs" or "command" or "builtin" or "alias" or "trap" or "time" or "timeout" or "nohup" or "setsid" or "nice" or "watch" or "parallel" or "invoke-expression" or "iex" or "start-process" or "start" or "call": return "runs another command BeagleTerm cannot check";
            case "bash" or "sh" or "zsh" or "dash" or "fish" or "ksh" or "pwsh" or "powershell" or "cmd" or "busybox": return "starts another shell";
            case "python" or "python3" or "py" or "node" or "deno" or "ruby" or "perl" or "php" or "osascript" or "cscript" or "wscript" or "mshta" or "rundll32" or "lua" or "awk" or "gawk": return "runs a script BeagleTerm cannot check";
            default: return null;
        }
    }

    internal static string GitRisk(string sub, IReadOnlyList<string> args) => sub switch
    {
        "push" => "pushes to a remote repository",
        "pull" or "fetch" or "clone" or "ls-remote" or "submodule" => "talks to a remote repository",
        "reset" when args.Contains("--hard") => "throws away local changes",
        "reset" or "checkout" or "switch" or "restore" => "changes or throws away local work",
        "clean" => "deletes files git does not know about",
        "rebase" or "filter-branch" or "filter-repo" or "reflog" or "gc" or "prune" or "update-ref" or "replace" => "rewrites history",
        "commit" when args.Contains("--amend") => "rewrites history",
        "commit" or "merge" or "cherry-pick" or "revert" or "am" => "adds to the project's history",
        "config" => "changes git settings",
        _ => "runs a git command that is not on the read-only list",
    };

    internal static bool IsProgramFile(string path) =>
        new[] { ".dll", ".exe", ".so", ".dylib", ".node", ".jar" }.Any(x => path.EndsWith(x, StringComparison.OrdinalIgnoreCase));

    /// <summary>The program's bare name: no folder, no .exe, lower case.</summary>
    internal static string Name(string program)
    {
        var name = program[(program.LastIndexOfAny(['/', '\\']) + 1)..].ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) || name.EndsWith(".cmd", StringComparison.Ordinal) ? name[..^4] : name;
    }

    internal static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";

    /// <summary>Variables that only change how output looks.</summary>
    internal static bool HarmlessVariable(string name) =>
        name is "CI" or "FORCE_COLOR" or "NO_COLOR" or "TERM" or "COLUMNS" or "LANG" or "LC_ALL" or "TZ" or "NODE_ENV" or "DOTNET_NOLOGO" or "DOTNET_CLI_TELEMETRY_OPTOUT";
}
