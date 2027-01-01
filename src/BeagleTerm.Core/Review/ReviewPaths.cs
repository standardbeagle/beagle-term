using System.Text.RegularExpressions;

namespace BeagleTerm.Review;

/// <summary>Where a path in a request really leads, and whether the reviewer may wave it through.</summary>
/// <remarks>
/// Containment in the sense of AGENTS.md security requirement 1, as far as a reviewer can go: each segment is walked on
/// the file system the way the kernel walks it (a link is followed BEFORE a <c>..</c> after it), and where it ends up
/// must be inside the project's own real folder. What it cannot do is hold the file open: the agent opens it later, so
/// a link swapped in between is not caught. That is one of the reasons this is a filter and not a sandbox.
/// </remarks>
internal sealed partial class ReviewPaths
{
    private static readonly StringComparison Compare = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ReviewShell _shell;
    private readonly string _chatCwd;

    /// <summary>The folder the project's git runs hooks from, when its config names one inside the project (<c>core.hooksPath</c>).</summary>
    private readonly string? _hooks;

    /// <summary>The project's real folder, or null when the chat's folder is too broad to be one.</summary>
    public string? Root { get; }

    public ReviewPaths(string chatCwd, ReviewShell shell)
    {
        _shell = shell;
        _chatCwd = chatCwd;
        Root = ProjectRoot(chatCwd);
        _hooks = Root is null ? null : HooksFolder(Root);
    }

    /// <summary>Reads <c>core.hooksPath</c> from the repository's own config, without git: a relative one is inside the project.</summary>
    private static string? HooksFolder(string root)
    {
        try
        {
            var git = Path.Combine(root, ".git");
            if (File.Exists(git))
            {
                // A linked worktree: `gitdir: <main>/.git/worktrees/<name>`, whose commondir holds the shared config.
                var line = File.ReadLines(git).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
                if (line is null) return null;
                git = Path.GetFullPath(Path.Combine(root, line["gitdir:".Length..].Trim()));
                if (File.Exists(Path.Combine(git, "commondir"))) git = Path.GetFullPath(Path.Combine(git, File.ReadAllText(Path.Combine(git, "commondir")).Trim()));
            }
            var config = new FileInfo(Path.Combine(git, "config"));
            if (!config.Exists || config.Length > 1024 * 1024) return null;
            var match = File.ReadLines(config.FullName).Select(l => HooksPath().Match(l)).LastOrDefault(m => m.Success);
            return match is null ? null : Physical(root, match.Groups[1].Value.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The repository the chat works in (the nearest folder up with a <c>.git</c>), else the chat's own folder. Null for
    /// a home folder, a drive or file-system root, or a folder above the home folder: "inside the project" means
    /// nothing there, so everything is asked.
    /// </summary>
    private static string? ProjectRoot(string cwd)
    {
        if (!Path.IsPathFullyQualified(cwd) || !Directory.Exists(cwd)) return null;
        if (Physical(Path.GetPathRoot(cwd)!, cwd) is not { } real) return null;
        var root = real;
        var repository = false;
        for (var d = new DirectoryInfo(real); d is not null; d = d.Parent)
        {
            var git = Path.Combine(d.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) { root = d.FullName; repository = true; break; }
        }
        root = Path.TrimEndingDirectorySeparator(root);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0 && Physical(Path.GetPathRoot(home)!, home) is { } h)
        {
            if (Same(root, h) || Under(h, root)) return null;
            // ~/.config, ~/.ssh, ~/.local/bin: settings and programs that run by themselves, repository or not. Another dot
            // folder may hold a real checkout (~/.claude/worktrees/x), so there a repository is asked for.
            if (Under(root, h) && Path.GetRelativePath(h, root).Split(Path.DirectorySeparatorChar)[0] is var first
                && (Personal().IsMatch(first) || (first.StartsWith('.') && !repository))) return null;
        }
        if (Same(root, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root)!)) || Path.GetPathRoot(root) == root) return null;
        // /etc, /tmp, C:\Windows: a system folder right under the root is everybody's, never one project.
        if (string.Equals(Path.GetDirectoryName(root), Path.GetPathRoot(root), Compare) && System().IsMatch(Path.GetFileName(root))) return null;
        return root;
    }

    internal readonly record struct Found(string? Real, string? Problem);

    /// <summary>The real place <paramref name="raw"/> names from <paramref name="cwd"/>, or the question it raises.</summary>
    public Found Locate(string raw, string cwd)
    {
        if (Root is null) return new(null, "this chat isn't working in a project folder");
        if (raw.Length == 0 || raw.Length > 4096 || raw.Any(char.IsControl)) return new(null, "it names a path BeagleTerm cannot read");
        if (raw.StartsWith('~')) return new(null, "it goes into your home folder");
        if (raw.Contains("://", StringComparison.Ordinal)) return new(null, "it names a web or file address, not a path");
        if (SpellingProblem(raw) is { } spelling) return new(null, spelling);

        // A drive is elsewhere on another system (the tests).
        if (_shell == ReviewShell.Windows && !OperatingSystem.IsWindows() && raw.Length > 1 && raw[1] == ':') return new(null, "it goes outside the project folder");
        raw = Slashes(raw);

        var from = cwd;
        if (!Path.IsPathRooted(raw))
        {
            // The request names this folder, so it is looked at on disk only when its spelling may be: a network path would be connected to.
            if (!Same(cwd, _chatCwd) && !Same(cwd, Root) && !Under(cwd, Root) && SpellingProblem(cwd) is { } folder) return new(null, folder);
            if (Physical(cwd, cwd) is not { } at) return new(null, "its path could not be followed");
            if (!Same(at, Root) && !Under(at, Root)) return new(at, "it goes outside the project folder");
            if (!InANameOfRoot(cwd, at)) return new(null, "its folder is reached through a link into the middle of the project");
            from = at;
            if (GoesAboveRoot(from, raw)) return new(null, "it goes outside the project folder");
        }
        if (Physical(from, raw) is not { } real) return new(null, "its path could not be followed");
        if (!Same(real, Root) && !Under(real, Root)) return new(real, "it goes outside the project folder");
        // `link/../x` is beside the link by spelling, and beside what it leads to for the kernel: no one place to name.
        var spelled = Path.GetFullPath(Path.Combine(from, raw));
        if (Physical(spelled, spelled) is not { } same || !Same(same, real)) return new(null, "it goes back up through a link");
        return new(real, null);
    }

    /// <summary>
    /// <see cref="Locate"/> for a folder that later steps run in. A shell remembers it by its spelling, so one reached through a link
    /// into the middle of the project is asked about: a later <c>..</c> would lead elsewhere than from the real folder.
    /// </summary>
    public Found LocateFolder(string raw, string cwd)
    {
        var at = Locate(raw, cwd);
        return at.Problem is not null || InANameOfRoot(Path.Combine(cwd, Slashes(raw)), at.Real!) ? at
            : new(null, "it goes through a link into the middle of the project");
    }

    /// <summary>A Windows path read on another system (the tests): its separators are separators there too.</summary>
    private string Slashes(string raw) => _shell == ReviewShell.Windows && !OperatingSystem.IsWindows() ? raw.Replace('\\', '/') : raw;

    /// <summary>
    /// Whether a relative path climbs above <see cref="Root"/> on its way, also when it comes back by the root's own name: beside
    /// another name for the root lies another folder of that name.
    /// </summary>
    private bool GoesAboveRoot(string from, string raw)
    {
        foreach (var segment in raw.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment != "..") from = Path.Combine(from, segment);
            else if (Same(from, Root!)) return true;
            else from = Path.GetDirectoryName(from) ?? from;
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="cwd"/>, really <paramref name="real"/>, is that folder within the project as some name for
    /// <see cref="Root"/> shows it. Then <c>..</c>, as far up as the root, leads to the same place for a program that follows links and for one that goes
    /// by spelling (Win32, Node). Through a link to a folder inside the project the second kind leaves the project.
    /// </summary>
    private bool InANameOfRoot(string cwd, string real)
    {
        if (Same(cwd, real)) return true;
        var named = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        for (var inside = real; !Same(inside, Root!); inside = Path.GetDirectoryName(inside)!)
        {
            if (!string.Equals(Path.GetFileName(named), Path.GetFileName(inside), Compare) || Path.GetDirectoryName(named) is not { } up) return false;
            named = up;
        }
        return Physical(named, named) is { } root && Same(root, Root!);
    }

    /// <summary>What is wrong with a path by its spelling alone, or null. Touches no disk.</summary>
    private string? SpellingProblem(string raw)
    {
        // On Windows a network path is one in every shell; `\??\UNC\server` is one too.
        if ((_shell == ReviewShell.Windows || OperatingSystem.IsWindows()) && raw.Length > 1 && raw[0] is '\\' or '/' && raw[1] is '\\' or '/' or '?')
            return "it names a network or device path";
        if (_shell == ReviewShell.Windows)
        {
            // A second colon is an alternate data stream; a drive with no slash (C:x) depends on that drive's own folder.
            var colon = raw.IndexOf(':');
            if (colon >= 0 && (colon != 1 || raw.IndexOf(':', 2) >= 0 || raw.Length < 3 || raw[2] is not ('\\' or '/')))
                return "it names a path in a way BeagleTerm does not check";
            if (ShortName().IsMatch(raw)) return "it uses a shortened Windows path";
            foreach (var s in raw.Split('\\', '/'))
                if (s is not ("." or "..") && s.Length > 0 && (s[^1] is '.' or ' ' || Device().IsMatch(s)))
                    return "it names a path in a way BeagleTerm does not check";
        }
        else if (raw.Contains('\\')) return "it names a path in a way BeagleTerm does not check";
        return null;
    }

    /// <summary>
    /// Why a write to <paramref name="raw"/> is the user's to allow, or null for an ordinary file of the project: outside
    /// it, a secret, what steers git, an editor or an agent, or an installed package.
    /// </summary>
    public string? WriteProblem(string raw, string cwd)
    {
        var at = Locate(raw, cwd);
        if (at.Problem is { } problem) return problem;
        var rel = Relative(at.Real!);
        if (rel == ".") return "it names a folder, not a file";
        if (IsSecret(Last(raw)) || IsSecret(rel)) return "changes a file that may hold secrets";
        // A folder git runs hooks from, or a bare repository (its config and hooks sit in plain sight, with no .git).
        if (_hooks is { } hooks && (Same(at.Real!, hooks) || Under(at.Real!, hooks))) return "changes a git hook, which runs by itself";
        for (var dir = Path.GetDirectoryName(at.Real!); dir is not null && !Same(dir, Root!); dir = Path.GetDirectoryName(dir))
            if (File.Exists(Path.Combine(dir, "HEAD")) && Directory.Exists(Path.Combine(dir, "objects"))) return "changes another git repository's own files";
        if (IsControl(Last(raw)) || IsControl(rel)) return "changes a file that runs by itself, or that steers git, an editor, an agent or CI";
        return IsInstalled(rel) ? "changes installed packages" : null;
    }

    /// <summary>Why a read of <paramref name="raw"/> is the user's to allow, or null. With no project only a secret is.</summary>
    public string? ReadProblem(string raw, string cwd)
    {
        if (IsSecret(Last(raw))) return "reads a file that may hold secrets";
        if (Root is null) return null;
        var at = Locate(raw, cwd);
        return at.Problem ?? (IsSecret(Relative(at.Real!)) ? "reads a file that may hold secrets" : null);
    }

    /// <summary>The name as the request spells it: a link called <c>.env</c> is a secret whatever it points at. Only the
    /// last part, or a folder ABOVE the project (<c>~/.claude/worktrees/x</c>) would mark everything in it.</summary>
    internal static string Last(string raw) => raw.TrimEnd('/', '\\')[(raw.TrimEnd('/', '\\').LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>Walks <paramref name="path"/> from <paramref name="from"/> as the file system does. Null when a link cannot be followed.</summary>
    internal static string? Physical(string from, string path)
    {
        try
        {
            var current = Path.IsPathRooted(path) ? Path.GetPathRoot(Path.GetFullPath(path))! : from;
            var rest = Path.IsPathRooted(path) ? path[Path.GetPathRoot(path)!.Length..] : path;
            foreach (var segment in rest.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0 || segment == ".") continue;
                if (segment == "..") { current = Path.GetDirectoryName(current) ?? current; continue; }
                var next = Path.Combine(current, segment);
                FileSystemInfo? info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                // LinkTarget is set for a dangling link too, which neither Exists sees.
                if (info.LinkTarget is not null)
                {
                    if (info.ResolveLinkTarget(returnFinalTarget: true) is not { } target) return null;
                    // The target's own parents may be links: walk it from its root.
                    var full = target.FullName;
                    if (string.Equals(full, next, Compare)) return null;
                    if (Physical(Path.GetPathRoot(full)!, full) is not { } real) return null;
                    current = real;
                    continue;
                }
                if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                current = next;
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or global::System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), Compare);

    internal static bool Under(string path, string root) =>
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Compare);

    public string Relative(string real) => Path.GetRelativePath(Root!, real).Replace('\\', '/');

    // --- names ----------------------------------------------------------------------------------------------------------

    /// <summary>A file whose name says it holds a password, key or token. Matched on any segment: <c>.aws/config</c> too.</summary>
    public static bool IsSecret(string path) => path.Split('/', '\\').Any(s => Secret().IsMatch(s) && !Example().IsMatch(s));

    /// <summary>A place where a write changes how git, an agent, an editor or a hook behaves rather than the project itself.</summary>
    public static bool IsControl(string relative) => relative.Split('/', '\\').Any(s => Control().IsMatch(s));

    /// <summary>Installed packages: not the user's code, and what the project's tools run.</summary>
    public static bool IsInstalled(string relative) => relative.Split('/', '\\').Any(s => Installed().IsMatch(s));

    /// <summary>A file that decides what a build, test or lint command runs.</summary>
    public static bool DefinesCommands(string relative) =>
        Definition().IsMatch(relative.Split('/', '\\')[^1]) || IsControl(relative) || IsInstalled(relative);

    /// <summary>A folder build tools write. Only believed when git ignores it as well.</summary>
    public static bool IsBuildOutput(string relative) => relative.Split('/', '\\').Any(s => Output().IsMatch(s));

    [GeneratedRegex(@"^(bin|boot|dev|etc|home|lib.*|media|mnt|opt|private|proc|root|run|sbin|srv|sys|system|library|applications|tmp|temp|usr|var|volumes|users|windows|program files.*|programdata|users)$", RegexOptions.IgnoreCase)]
    private static partial Regex System();
    [GeneratedRegex(@"^(\.config|\.ssh|\.gnupg|\.aws|\.kube|\.local|bin|library)$", RegexOptions.IgnoreCase)] private static partial Regex Personal();
    [GeneratedRegex(@"^\s*hooksPath\s*=\s*(.+?)\s*$", RegexOptions.IgnoreCase)] private static partial Regex HooksPath();
    [GeneratedRegex(@"~\d")] private static partial Regex ShortName();
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d|conin\$|conout\$)(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex Device();
    [GeneratedRegex(@"^(\.env(\..+)?|.+\.env|\.envrc|.*\.(pem|key|pfx|p12|jks|keystore|kdbx|ppk|tfstate|tfvars|ovpn)|id_(rsa|dsa|ecdsa|ed25519).*|\.ssh|\.aws|\.azure|\.gnupg|\.kube|\.docker|\.gcloud|\.netrc|_netrc|\.npmrc|\.pypirc|\.yarnrc(\.yml)?|\.git-credentials|\.htpasswd|\.pgpass|credentials(\..+)?|secrets?(\..+)?|.*service[-_]?account.*\.json|.*(token|password)s?\.(txt|json|ya?ml))$", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();
    [GeneratedRegex(@"\.(example|sample|template|dist)$", RegexOptions.IgnoreCase)] private static partial Regex Example();
    // What runs by itself, or steers something that does, once the file is there: git and its hooks; an agent's, an
    // editor's or a container's settings; CI; a shell's, a language's or a debugger's start-up file; a folder hook. Build
    // files are not here: they run when a build is run, and that is asked or reviewed on its own (DefinesCommands).
    [GeneratedRegex(@"^(\.git|\.hg|\.svn|\.jj|\.gitattributes|\.gitmodules|\.gitconfig|\.husky|\.githooks|\.hooks|hooks\.json|\.pre-commit.*|lefthook.*|\.lefthook.*|\.lintstagedrc.*|\.overcommit\.yml" +
        @"|\.claude|\.claude-plugin|\.gemini|\.agents?|\.codex|\.cursor|\.cursorrules|\.windsurf.*|\.cline.*|\.roo.*|\.kiro|\.continue|\.aider.*|\.copilot|\.opencode|opencode\.jsonc?|\.beagle-?term.*|\.mcp\.json|mcp(_config)?\.json|agents\.md|claude(\.local)?\.md|gemini\.md|copilot-instructions\.md|skill\.md" +
        @"|\.vscode|\.vs|\.idea|\.zed|.*\.code-workspace|.*\.sublime-project|\.devcontainer.*|devcontainer\.json|\.vimrc|\.nvimrc|\.exrc|\.nvim\.lua|\.lvimrc|\.emacs.*|\.dir-locals\.el" +
        @"|\.github|\.gitea|\.forgejo|\.gitlab-ci.*|\.gitlab|\.circleci|\.travis\.yml|\.buildkite|\.drone\.ya?ml|\.woodpecker.*|\.teamcity|jenkinsfile.*|azure-pipelines.*|bitbucket-pipelines\.yml|appveyor\.yml|\.appveyor\.yml|buildspec.*\.ya?ml|cloudbuild.*\.ya?ml|\.cirrus\.yml" +
        @"|\.bashrc|\.bash_.*|\.zsh.*|\.zprofile|\.zlog(in|out)|\.profile|\.psbashrc|\.kshrc|\.cshrc|\.tcshrc|\.inputrc|\.login|\.logout|config\.fish|.*profile\.ps1|\.tmux\.conf|\.screenrc" +
        @"|\.direnv|\.mise.*|mise\..*toml|\.autoenv.*|\.env\.zsh|\.gdbinit|\.lldbinit|\.rprofile|\.renviron|\.irbrc|\.pryrc|\.pythonrc.*|.*\.pth|(site|user)customize\.py|autorun\.inf|desktop\.ini|.*\.(desktop|lnk|url|scf|service|plist))$", RegexOptions.IgnoreCase)]
    private static partial Regex Control();
    [GeneratedRegex(@"^(node_modules|\.venv|venv|site-packages|\.yarn|\.pnpm-store|vendor)$", RegexOptions.IgnoreCase)] private static partial Regex Installed();
    [GeneratedRegex(@"^(package\.json|pnpm-workspace\.yaml|\.pnpmfile\.c?js|bunfig\.toml|.*\.config\.[cm]?[jt]sx?|.*\.setup\.[cm]?[jt]sx?|.*\.conf\.[cm]?[jt]s|gulpfile.*|gruntfile.*|binding\.gyp|\..*rc(\..+)?|gnu?makefile|makefile.*|.*\.mk|cmakelists\.txt|.*\.cmake|.*\.(cs|fs|vb|vcx)proj|.*\.(props|targets|sln|slnx|rsp|runsettings)|global\.json|nuget\.config|dotnet-tools\.json|xunit\.runner\.json|.*\.gradle(\.kts)?|gradle.*\.properties|gradlew(\.bat)?|mvnw(\.cmd)?|pom\.xml|cargo\.toml|build\.rs|rust-toolchain(\.toml)?|go\.(mod|work)|pyproject\.toml|setup\.(py|cfg)|conftest\.py|tox\.ini|pytest\.ini|mypy\.ini|noxfile\.py|ruff\.toml|\.coveragerc|justfile|taskfile\.ya?ml|rakefile|gemfile|composer\.json|tsconfig.*\.json|turbo\.json|nx\.json|project\.json|lerna\.json|jest.*\.json|\.tool-versions|\.nvmrc|\.python-version|.*\.(sh|bash|ps1|psm1|cmd|bat))$", RegexOptions.IgnoreCase)]
    private static partial Regex Definition();
    [GeneratedRegex(@"^(dist|build|out|target|bin|obj|coverage|\.next|\.nuxt|\.turbo|\.cache|\.parcel-cache|__pycache__|\.pytest_cache|\.mypy_cache|\.ruff_cache|test-results|playwright-report|testresults)$", RegexOptions.IgnoreCase)]
    private static partial Regex Output();
}
