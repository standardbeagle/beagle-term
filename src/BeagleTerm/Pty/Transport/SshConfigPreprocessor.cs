using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Makes an OpenSSH client config that uses <c>Match exec</c> readable by Tmds.Ssh.
///
/// <para>
/// Tmds.Ssh parses <c>~/.ssh/config</c> itself and throws <c>NotImplementedException("Unsupported
/// attribute: exec")</c> on the first <c>Match … exec "…"</c> it evaluates — so one such line
/// anywhere in a config made every SSH connect fail, reported as "the host could not be reached".
/// A real fleet config uses it to pick a route (<c>Match originalhost box exec "tailscale ip -4 |
/// findstr …"</c>), and the system <c>ssh</c> honours it.
/// </para>
/// <para>
/// So the criterion is evaluated here, the way OpenSSH evaluates it — the command run by the
/// platform shell (<c>cmd.exe</c> on Windows, as OpenSSH for Windows does; <c>/bin/sh</c>
/// elsewhere), exit status 0 meaning "matches", <c>!exec</c> inverted — and handed to Tmds.Ssh as a
/// rewritten copy of the config tree in which every <c>Match</c> that carried an <c>exec</c> has
/// been decided: a true line keeps only the criteria Tmds.Ssh evaluates itself, a false one is
/// replaced by a criterion that can never match. Everything else — <c>Host</c> blocks,
/// <c>Include</c> (re-pointed at rewritten copies, so an included file may use <c>exec</c> too),
/// <c>ProxyJump</c>, <c>IdentityFile</c> — is copied verbatim and stays Tmds.Ssh's to apply.
/// </para>
/// <para>
/// Criteria are evaluated left to right and stop at the first one that is false, as in OpenSSH,
/// so a command guarded by <c>localuser</c> or <c>originalhost</c> runs only where ssh would run it
/// (a config may rely on that: a <c>findstr</c> command that a POSIX shell cannot parse, guarded by
/// the Windows user name). <c>originalhost</c>, <c>localuser</c> and <c>all</c> are decided here for
/// that reason; <c>host</c>, <c>user</c>, <c>canonical</c>, <c>final</c> and <c>tagged</c> depend on
/// the config's own state and are left for Tmds.Ssh — a command that follows one of them is run
/// whatever it says, which can only run a command ssh would have skipped, never skip one it ran.
/// </para>
/// <para>
/// It also leaves out the few directives Tmds.Ssh knows but refuses at some values
/// (<see cref="RefusedUnless"/>: <c>CheckHostIP yes</c>, <c>KbdInteractiveAuthentication no</c> …). Up to
/// 0.19 an inverted check let them through unread; since 0.20 one in a <c>Host *</c> block fails
/// every connect. None of them says how to reach the host, so a connect without them is the one
/// BeagleTerm always made.
/// </para>
/// <para>
/// A config with none of these anywhere is not touched at all: the original paths are used.
/// The user's files are only ever READ (security requirement 4); the copies live in a private
/// directory of this process's own and go with it.
/// </para>
/// </summary>
internal static class SshConfigPreprocessor
{
    /// <summary>What a <c>Match</c> line is evaluated against, and what <c>%</c> tokens expand to.</summary>
    /// <param name="DecideOriginalHost">
    /// Decide <c>originalhost</c> here on EVERY <c>Match</c> line, not only on those carrying an
    /// <c>exec</c>. Set when the connect was named by an alias that resolved to a different
    /// address: Tmds.Ssh is handed the address (see <c>SshDestinationBuilder</c>) and would
    /// evaluate <c>Match originalhost &lt;alias&gt;</c> against it — false, where <c>ssh &lt;alias&gt;</c>
    /// says true.
    /// </param>
    internal sealed record MatchContext(string OriginalHost, string? RemoteUser, int Port, string LocalUser,
        bool DecideOriginalHost = false);

    /// <summary>The criterion a decided-false <c>Match</c> is rewritten to.</summary>
    internal const string NeverMatches = "originalhost beagleterm-unmatched.invalid";

    /// <summary>How long one <c>exec</c> may run before it is killed and counted as not matching.</summary>
    internal static TimeSpan ExecTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private const int MaxIncludeDepth = 16;

    /// <summary>
    /// The config paths to hand Tmds.Ssh for this connect: <paramref name="configPaths"/> itself
    /// when nothing in the tree needs evaluating, else the rewritten copies.
    /// </summary>
    /// <param name="runExec">Runs an expanded <c>exec</c> command; true when it exited 0.</param>
    /// <param name="outputDir">Where rewritten copies go; created on demand.</param>
    internal static IReadOnlyList<string> Prepare(
        IReadOnlyList<string> configPaths, MatchContext context,
        Func<string, bool>? runExec = null, string? outputDir = null)
    {
        var tops = configPaths.Where(File.Exists).Select(Path.GetFullPath).ToList();
        Func<string, bool> needsDeciding = context.DecideOriginalHost
            ? t => IsExecCriterion(t) || IsOriginalHostCriterion(t)
            : IsExecCriterion;
        bool NeedsRewriting(string keyword, string args) =>
            (keyword.Equals("match", StringComparison.OrdinalIgnoreCase) && Tokenize(args).Any(needsDeciding))
            || IsRefusedByTmdsSsh(keyword, args);
        if (!tops.Any(top => TreeUses(top, Path.GetDirectoryName(top)!, NeedsRewriting, 0, new HashSet<string>(PathComparer))))
            return configPaths;

        var rewriter = new Rewriter(context, runExec ?? RunExec, outputDir ?? PrivateOutputDir.Value);
        return tops.Select(top => rewriter.Rewrite(top, Path.GetDirectoryName(top)!, 0)).ToList();
    }

    /// <summary>
    /// The first file in the tree whose lines use <paramref name="word"/> as a keyword or a
    /// <c>Match</c> criterion, for naming it in an error. Null when none does.
    /// </summary>
    internal static string? LocateDirective(IReadOnlyList<string> configPaths, string word)
    {
        foreach (var top in configPaths.Where(File.Exists).Select(Path.GetFullPath))
        {
            var found = Locate(top, Path.GetDirectoryName(top)!, word, 0, new HashSet<string>(PathComparer));
            if (found is not null) return found;
        }
        return null;
    }

    private static string? Locate(string file, string includeBase, string word, int depth, HashSet<string> seen)
    {
        if (depth > MaxIncludeDepth || !seen.Add(file)) return null;
        foreach (var line in ReadLines(file))
        {
            var (keyword, args) = SplitDirective(line);
            if (keyword is null) continue;
            if (keyword.Equals(word, StringComparison.OrdinalIgnoreCase)) return file;
            if (keyword.Equals("match", StringComparison.OrdinalIgnoreCase)
                && Tokenize(args).Any(t => t.TrimStart('!').Equals(word, StringComparison.OrdinalIgnoreCase)))
                return file;
            if (keyword.Equals("include", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var included in ResolveIncludes(args, includeBase))
                {
                    if (Locate(included, includeBase, word, depth + 1, seen) is { } hit) return hit;
                }
            }
        }
        return null;
    }

    private static bool TreeUses(string file, string includeBase, Func<string, string, bool> uses, int depth, HashSet<string> seen)
    {
        if (depth > MaxIncludeDepth || !seen.Add(file)) return false;
        foreach (var line in ReadLines(file))
        {
            var (keyword, args) = SplitDirective(line);
            if (keyword is null) continue;
            if (uses(keyword, args)) return true;
            if (keyword.Equals("include", StringComparison.OrdinalIgnoreCase)
                && ResolveIncludes(args, includeBase).Any(f => TreeUses(f, includeBase, uses, depth + 1, seen)))
                return true;
        }
        return false;
    }

    /// <summary>Directives Tmds.Ssh does not implement and accepts only at this one value, throwing at any other.</summary>
    private static readonly Dictionary<string, string> RefusedUnless = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PermitLocalCommand"] = "no",
        ["CheckHostIP"] = "no",
        ["CanonicalizeHostname"] = "no",
        ["ClearAllForwardings"] = "no",
        ["KbdInteractiveAuthentication"] = "yes",
    };

    private static bool IsRefusedByTmdsSsh(string keyword, string args) =>
        RefusedUnless.TryGetValue(keyword, out var accepted)
        && !string.Equals(Tokenize(args).FirstOrDefault(), accepted, StringComparison.OrdinalIgnoreCase);

    private static bool IsExecCriterion(string token) =>
        token.TrimStart('!').Equals("exec", StringComparison.OrdinalIgnoreCase);

    private static bool IsOriginalHostCriterion(string token) =>
        token.TrimStart('!').Equals("originalhost", StringComparison.OrdinalIgnoreCase);

    private sealed class Rewriter(MatchContext context, Func<string, bool> runExec, string outputDir)
    {
        // Each file is rewritten once per connect, whatever includes it how often.
        private readonly Dictionary<string, string> _done = new(PathComparer);

        public string Rewrite(string file, string includeBase, int depth)
        {
            if (_done.TryGetValue(file, out var existing)) return existing;
            if (depth > MaxIncludeDepth)
                throw new SshConfigException("Include", file, $"Include nested deeper than {MaxIncludeDepth} levels");
            _done[file] = file; // a cycle reaches the original rather than recursing forever

            var output = new StringBuilder();
            foreach (var line in ReadLines(file))
            {
                var (keyword, args) = SplitDirective(line);
                if (keyword is not null && keyword.Equals("match", StringComparison.OrdinalIgnoreCase))
                {
                    output.Append(RewriteMatch(line, args, file)).Append('\n');
                }
                else if (keyword is not null && keyword.Equals("include", StringComparison.OrdinalIgnoreCase))
                {
                    // Re-pointed at rewritten copies, by absolute path: the copy lives elsewhere, so
                    // a relative include would no longer resolve where ssh resolves it.
                    var copies = ResolveIncludes(args, includeBase)
                        .Select(f => Rewrite(f, includeBase, depth + 1))
                        .ToList();
                    if (copies.Count > 0)
                        output.Append("Include ").Append(string.Join(' ', copies.Select(Quote))).Append('\n');
                }
                else if (keyword is null || !IsRefusedByTmdsSsh(keyword, args))
                {
                    output.Append(line).Append('\n');
                }
            }

            var copy = WriteCopy(file, output.ToString());
            _done[file] = copy;
            return copy;
        }

        private string RewriteMatch(string line, string args, string file)
        {
            var tokens = Tokenize(args);
            if (!tokens.Any(IsExecCriterion)
                && !(context.DecideOriginalHost && tokens.Any(IsOriginalHostCriterion)))
                return line;

            var kept = new List<string>();
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                var negated = token.StartsWith('!');
                var name = token.TrimStart('!').ToLowerInvariant();

                bool? decided;
                string? argument = null;
                switch (name)
                {
                    case "all":
                        decided = true;
                        break;
                    case "canonical" or "final":
                        decided = null;
                        break;
                    case "exec" or "originalhost" or "localuser" or "host" or "user" or "tagged" or "localnetwork":
                        if (i + 1 >= tokens.Count)
                            throw new SshConfigException(name, file, $"Match {name} has no argument");
                        argument = tokens[++i];
                        decided = name switch
                        {
                            "exec" => runExec(Expand(argument)),
                            "originalhost" => MatchesPatternList(context.OriginalHost, argument, ignoreCase: true),
                            "localuser" => MatchesPatternList(context.LocalUser, argument, ignoreCase: OperatingSystem.IsWindows()),
                            _ => null,
                        };
                        break;
                    default:
                        throw new SshConfigException(name, file, $"unknown Match criterion '{name}'");
                }

                if (decided is null)
                {
                    kept.Add(argument is null ? token : $"{token} {QuoteIfNeeded(argument)}");
                    continue;
                }

                if (decided.Value == negated)
                    return "Match " + NeverMatches; // false: stop here, as ssh does
            }

            return "Match " + (kept.Count == 0 ? "all" : string.Join(' ', kept));
        }

        /// <summary>The <c>%</c> tokens ssh expands in a <c>Match exec</c> command.</summary>
        private string Expand(string command)
        {
            var sb = new StringBuilder(command.Length);
            for (var i = 0; i < command.Length; i++)
            {
                if (command[i] != '%' || i + 1 >= command.Length)
                {
                    sb.Append(command[i]);
                    continue;
                }
                var token = command[++i];
                sb.Append(token switch
                {
                    '%' => "%",
                    // %h is the target host as configured so far; before any HostName applies that
                    // is the host as given, which is what is known here.
                    'h' or 'n' => context.OriginalHost,
                    'p' => context.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    'r' => context.RemoteUser ?? context.LocalUser,
                    'u' => context.LocalUser,
                    'd' => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    'l' => System.Net.Dns.GetHostName(),
                    'L' => System.Net.Dns.GetHostName().Split('.')[0],
                    _ => "%" + token,
                });
            }
            return sb.ToString();
        }

        private string WriteCopy(string original, string content)
        {
            Directory.CreateDirectory(outputDir);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original + "\n" + content)))[..16];
            var path = Path.Combine(outputDir, $"{Path.GetFileName(original)}.{hash}.conf");
            if (!File.Exists(path))
            {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                try
                {
                    File.Move(temp, path, overwrite: true);
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path))
                {
                    // Another connect wrote the same copy first and is reading it — Windows refuses
                    // to replace an open file ("Access to the path is denied"). The name is a hash of
                    // the content, so the file already there is this one. Two hosts restored at once
                    // used to fail one of them at ssh:auth on exactly this.
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            return path;
        }
    }

    // --- Parsing, as ssh_config(5) reads a line ----------------------------------------------

    private static IEnumerable<string> ReadLines(string file)
    {
        try { return File.ReadAllLines(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The keyword (null for a blank or comment line) and the rest of the line.</summary>
    internal static (string? Keyword, string Args) SplitDirective(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] == '#') return (null, "");
        var end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]) && trimmed[end] != '=') end++;
        var keyword = trimmed[..end];
        var rest = trimmed[end..].TrimStart();
        if (rest.StartsWith('=')) rest = rest[1..].TrimStart();
        return (keyword, rest);
    }

    /// <summary>Whitespace-separated arguments, double quotes grouping (and removed).</summary>
    internal static List<string> Tokenize(string args)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var any = false;
        foreach (var c in args)
        {
            if (c == '"') { inQuotes = !inQuotes; any = true; continue; }
            if (!inQuotes && c == '#' && current.Length == 0 && !any) break; // trailing comment
            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (any) { tokens.Add(current.ToString()); current.Clear(); any = false; }
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (inQuotes) throw new SshConfigException("Match", null, "unbalanced quotes");
        if (any) tokens.Add(current.ToString());
        return tokens;
    }

    private static string Quote(string value) => "\"" + value + "\"";

    private static string QuoteIfNeeded(string value) =>
        value.Any(char.IsWhiteSpace) ? Quote(value) : value;

    /// <summary>OpenSSH's pattern list: comma-separated, <c>*</c>/<c>?</c> wildcards, a matching <c>!</c> pattern vetoes.</summary>
    internal static bool MatchesPatternList(string value, string list, bool ignoreCase)
    {
        var matched = false;
        foreach (var raw in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var negated = raw.StartsWith('!');
            var pattern = negated ? raw[1..] : raw;
            if (!Wildcard(value, pattern, ignoreCase)) continue;
            if (negated) return false;
            matched = true;
        }
        return matched;
    }

    private static bool Wildcard(string value, string pattern, bool ignoreCase)
    {
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(value, regex,
            ignoreCase ? System.Text.RegularExpressions.RegexOptions.IgnoreCase : System.Text.RegularExpressions.RegexOptions.None);
    }

    /// <summary>
    /// The files an <c>Include</c> names, in glob order: <c>~</c> expanded, a relative path taken
    /// against the including tree's own directory (<c>~/.ssh</c> for the user config, as ssh does),
    /// a wildcard in the file name expanded. A pattern that matches nothing is skipped, as in ssh.
    /// </summary>
    private static IEnumerable<string> ResolveIncludes(string args, string includeBase)
    {
        foreach (var raw in Tokenize(args))
        {
            var path = raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), raw[2..])
                : raw;
            if (!Path.IsPathRooted(path)) path = Path.Combine(includeBase, path);
            path = Path.GetFullPath(path);

            var name = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(path)!;
            if (name.IndexOfAny(['*', '?']) >= 0)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir, name).Order(StringComparer.Ordinal))
                    yield return f;
            }
            else if (File.Exists(path))
            {
                yield return path;
            }
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // --- Running a command as ssh does ------------------------------------------------------

    /// <summary>
    /// Runs a <c>Match exec</c> command through the platform shell, as ssh does: <c>cmd.exe</c> on
    /// Windows (so a Windows config's <c>findstr … &gt;NUL</c> works), <c>/bin/sh</c> elsewhere.
    /// Exit 0 matches. A command that cannot start, or outlives <see cref="ExecTimeout"/> (killed),
    /// does not match — ssh would wait for it, but a connect must not hang on a config line.
    /// </summary>
    internal static bool RunExec(string command)
    {
        var psi = OperatingSystem.IsWindows()
            // /s: strip exactly the outer quotes added here and run the rest as written.
            ? new ProcessStartInfo("cmd.exe") { Arguments = "/d /s /c \"" + command + "\"" }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return false;
            process.StandardInput.Close();
            var drainOut = process.StandardOutput.ReadToEndAsync();
            var drainErr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(ExecTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                Console.Error.WriteLine($"[SshConfig] Match exec timed out after {ExecTimeout.TotalSeconds:F0}s; treated as not matching");
                return false;
            }
            Task.WaitAll([drainOut, drainErr], TimeSpan.FromSeconds(2));
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"[SshConfig] Match exec could not run ({ex.Message}); treated as not matching");
            return false;
        }
    }

    // A directory of this process's own: the copies are the user's config, so never in a
    // world-readable place where /tmp is shared. A directory left by a process that has exited is
    // swept the next time one is made.
    //
    // The root is per USER and must be ours: it used to be one shared /tmp/beagle-term-ssh-config,
    // created 0700 only if absent — so whoever made it first owned it, and another user who had
    // planted it (or a symlink by that name) could read and replace the copies of this user's
    // config, ProxyCommand lines included. PrivateDirectory adopts it only as a real directory this
    // user owns, narrowed to 0700; otherwise a fresh private temp directory is used.
    private static readonly Lazy<string> PrivateOutputDir = new(() => CreatePrivateOutputDir(Path.GetTempPath()));

    internal static string CreatePrivateOutputDir(string tempRoot)
    {
        var root = Path.Combine(tempRoot, "beagle-term-ssh-config-" + SafeUserName());
        var pid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dir = Path.Combine(root, pid);
        if (PrivateDirectory.TryEnsure(root) && PrivateDirectory.TryEnsure(dir))
        {
            SweepExitedProcesses(root);
            return dir;
        }

        Console.Error.WriteLine($"[SshConfig] {root} is not a private directory of this user; using a fresh one");
        return Directory.CreateTempSubdirectory("beagle-term-ssh-config-").FullName; // 0700 on Unix
    }

    private static string SafeUserName()
    {
        var name = Environment.UserName;
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.Length == 0 || sb.ToString() is "." or ".." ? "user" : sb.ToString();
    }

    private static void SweepExitedProcesses(string root)
    {
        foreach (var stale in Directory.EnumerateDirectories(root))
        {
            if (!int.TryParse(Path.GetFileName(stale), out var pid) || pid == Environment.ProcessId) continue;
            try
            {
                using var _ = Process.GetProcessById(pid);
                continue; // still running (or the pid was reused: leave it, it is tiny)
            }
            catch (ArgumentException) { /* exited */ }
            try { Directory.Delete(stale, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// An SSH config this client cannot apply. Carries the directive and the file so the failure can
/// say what to change, instead of reading as an unreachable host.
/// </summary>
internal sealed class SshConfigException(string directive, string? file, string problem)
    : Exception($"SSH config {(file is null ? "" : file + ": ")}{problem}")
{
    public string Directive { get; } = directive;
    public string? File { get; } = file;
}
