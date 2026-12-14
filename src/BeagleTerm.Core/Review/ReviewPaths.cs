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

    /// <summary>The project's real folder, or null when the chat's folder is too broad to be one.</summary>
    public string? Root { get; }

    public ReviewPaths(string chatCwd, ReviewShell shell)
    {
        _shell = shell;
        Root = ProjectRoot(chatCwd);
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
        for (var d = new DirectoryInfo(real); d is not null; d = d.Parent)
        {
            var git = Path.Combine(d.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) { root = d.FullName; break; }
        }
        root = Path.TrimEndingDirectorySeparator(root);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0 && Physical(Path.GetPathRoot(home)!, home) is { } h && (Same(root, h) || Under(h, root))) return null;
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
        if (_shell == ReviewShell.Windows)
        {
            if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal)
                || raw.StartsWith(@"\/", StringComparison.Ordinal) || raw.StartsWith(@"/\", StringComparison.Ordinal))
                return new(null, "it names a network or device path");
            // A second colon is an alternate data stream; a drive with no slash (C:x) depends on that drive's own folder.
            var colon = raw.IndexOf(':');
            if (colon >= 0 && (colon != 1 || raw.IndexOf(':', 2) >= 0 || raw.Length < 3 || raw[2] is not ('\\' or '/')))
                return new(null, "it names a path in a way BeagleTerm does not check");
            if (ShortName().IsMatch(raw)) return new(null, "it uses a shortened Windows path");
            foreach (var s in raw.Split('\\', '/'))
                if (s is not ("." or "..") && s.Length > 0 && (s[^1] is '.' or ' ' || Device().IsMatch(s)))
                    return new(null, "it names a path in a way BeagleTerm does not check");
        }
        else if (raw.Contains('\\')) return new(null, "it names a path in a way BeagleTerm does not check");

        // A Windows path read on another system (the tests): its separators are separators there too, and a drive is elsewhere.
        if (_shell == ReviewShell.Windows && !OperatingSystem.IsWindows())
        {
            if (raw.Length > 1 && raw[1] == ':') return new(null, "it goes outside the project folder");
            raw = raw.Replace('\\', '/');
        }

        if (Physical(cwd, raw) is not { } real) return new(null, "its path could not be followed");
        if (!Same(real, Root) && !Under(real, Root)) return new(real, "it goes outside the project folder");
        return new(real, null);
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
        if (IsControl(Last(raw)) || IsControl(rel)) return "changes how git, an editor or an agent behaves in this project";
        return IsInstalled(rel) ? "changes installed packages" : null;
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
    [GeneratedRegex(@"~\d")] private static partial Regex ShortName();
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d|conin\$|conout\$)(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex Device();
    [GeneratedRegex(@"^(\.env(\..+)?|.+\.env|\.envrc|.*\.(pem|key|pfx|p12|jks|keystore|kdbx|ppk|tfstate|tfvars|ovpn)|id_(rsa|dsa|ecdsa|ed25519).*|\.ssh|\.aws|\.azure|\.gnupg|\.kube|\.docker|\.gcloud|\.netrc|_netrc|\.npmrc|\.pypirc|\.yarnrc(\.yml)?|\.git-credentials|\.htpasswd|\.pgpass|credentials(\..+)?|secrets?(\..+)?|.*service[-_]?account.*\.json|.*(token|password)s?\.(txt|json|ya?ml))$", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();
    [GeneratedRegex(@"\.(example|sample|template|dist)$", RegexOptions.IgnoreCase)] private static partial Regex Example();
    [GeneratedRegex(@"^(\.git|\.hg|\.svn|\.gitattributes|\.gitmodules|\.husky|\.githooks|\.claude|\.claude-plugin|\.gemini|\.agents?|\.codex|\.cursor|\.cursorrules|\.copilot|\.opencode|opencode\.jsonc?|\.beagle-?term.*|\.vscode|\.idea|\.github|\.gitlab-ci\.yml|\.mcp\.json|mcp(_config)?\.json|hooks\.json|agents\.md|claude(\.local)?\.md|gemini\.md|copilot-instructions\.md|skill\.md)$", RegexOptions.IgnoreCase)]
    private static partial Regex Control();
    [GeneratedRegex(@"^(node_modules|\.venv|venv|site-packages|\.yarn|\.pnpm-store|vendor)$", RegexOptions.IgnoreCase)] private static partial Regex Installed();
    [GeneratedRegex(@"^(package\.json|pnpm-workspace\.yaml|\.pnpmfile\.c?js|bunfig\.toml|.*\.config\.[cm]?[jt]sx?|.*\.setup\.[cm]?[jt]sx?|.*\.conf\.[cm]?[jt]s|gulpfile.*|gruntfile.*|binding\.gyp|\..*rc(\..+)?|gnu?makefile|makefile.*|.*\.mk|cmakelists\.txt|.*\.cmake|.*\.(cs|fs|vb|vcx)proj|.*\.(props|targets|sln|slnx|rsp|runsettings)|global\.json|nuget\.config|dotnet-tools\.json|xunit\.runner\.json|.*\.gradle(\.kts)?|gradle.*\.properties|gradlew(\.bat)?|mvnw(\.cmd)?|pom\.xml|cargo\.toml|build\.rs|rust-toolchain(\.toml)?|go\.(mod|work)|pyproject\.toml|setup\.(py|cfg)|conftest\.py|tox\.ini|pytest\.ini|mypy\.ini|noxfile\.py|ruff\.toml|\.coveragerc|justfile|taskfile\.ya?ml|rakefile|gemfile|composer\.json|tsconfig.*\.json|turbo\.json|nx\.json|project\.json|lerna\.json|jest.*\.json|\.tool-versions|\.nvmrc|\.python-version|.*\.(sh|bash|ps1|psm1|cmd|bat))$", RegexOptions.IgnoreCase)]
    private static partial Regex Definition();
    [GeneratedRegex(@"^(dist|build|out|target|bin|obj|coverage|\.next|\.nuxt|\.turbo|\.cache|\.parcel-cache|__pycache__|\.pytest_cache|\.mypy_cache|\.ruff_cache|test-results|playwright-report|testresults)$", RegexOptions.IgnoreCase)]
    private static partial Regex Output();
}
