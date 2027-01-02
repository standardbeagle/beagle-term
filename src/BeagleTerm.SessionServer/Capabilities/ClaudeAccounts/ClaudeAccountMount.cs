using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Cleanup;

namespace BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

/// <summary>
/// The accounts of <c>~/.claude-accounts</c> share the conversations of <c>~/.claude/projects</c>: each one's <c>projects</c> is that folder, by a
/// bind mount or a link. Where a mount did not come up, the folder beneath it is there, and Claude Code would begin an empty history in it. So no
/// claude is started or resumed on such an account. Linux only, as the mounts are (docs/features/claude-accounts.md).
/// </summary>
internal static partial class ClaudeAccountMount
{
    /// <summary>What dev-setup leaves in the folder beneath a mount. It names the mount's unit.</summary>
    internal const string Marker = "NOT-MOUNTED.txt";
    private const int MaxMarkerBytes = 4096;

    /// <summary>Why a claude with this environment must not start, for a person; null when it may.</summary>
    /// <param name="environment">All of what it gets: the account may be picked, inherited or typed in front of the command.</param>
    /// <param name="cwd">Where it starts: the config folder may be given from there.</param>
    /// <param name="identify">What a path leads to; null when nothing is there. A test names another.</param>
    public static string? WhyNot(IReadOnlyDictionary<string, string> environment, string? cwd, Func<string, FileIdentity?>? identify = null)
    {
        if (!OperatingSystem.IsLinux() || environment.GetValueOrDefault(ClaudeConversationAccount.Variable) is not { Length: > 0 } config) return null;
        var home = environment.GetValueOrDefault("HOME") is { } h && Path.IsPathFullyQualified(h) ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        config = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config, cwd is not null && Path.IsPathFullyQualified(cwd) ? cwd : home));
        var accounts = Path.Combine(Path.GetFullPath(home), ClaudeHost.AccountsDirName);
        if (!IsIn(accounts, config) && !IsIn(RepoPaths.RealPath(accounts), RepoPaths.RealPath(config))) return null;
        var projects = ClaudeSessionDirectory.ProjectsRootIn(config);
        try
        {
            identify ??= static path => FileFacts.Of(path, follow: true)?.Identity;
            if (identify(projects) is { } its && its == identify(ClaudeSessionDirectory.ProjectsRootIn(Path.Combine(home, ".claude")))) return null;
        }
        catch (IOException) { } // what can't be looked at is not known to be the same
        catch (EntryPointNotFoundException) { return null; } // a C library without statx can't tell any folder from another
        var name = Path.GetFileName(config);
        return $"Claude was not started: the projects folder of the account {(name.Length > 64 ? name[..64] + "…" : name)} is not ~/.claude/projects, so it would begin an empty history there. "
            + (UnitIn(projects) is { } unit ? $"Bring it back with: sudo systemctl start '{unit}' (or run dev-setup's deploy-claude-accounts.sh)."
                : "Bring it back with dev-setup's deploy-claude-accounts.sh.");
    }

    /// <summary>
    /// Refuses a start of claude on such an account, also behind <c>tman run … --</c> and <c>env NAME=value</c>. Not what begins no conversation,
    /// such as signing in, and not a shell's command line: there claude may only be named in a text.
    /// </summary>
    /// <exception cref="ClaudeAccountNotMountedException"/>
    public static void ThrowIfMissing(string program, IReadOnlyList<string>? args, IReadOnlyDictionary<string, string> environment, string? cwd)
    {
        string[] words = [program, .. args ?? []];
        if (ClaudeResumeArgv.ProgramName(program) == "tman" && Array.IndexOf(words, "--") is var end and > 0 && end + 1 < words.Length) words = words[(end + 1)..];
        var its = new Dictionary<string, string>(environment);
        var (started, startedArgs) = SpawnCommandResolver.ApplyEnvPrefix(words[0], words[1..], its);
        if (AgentProcessDetector.Match(new(0, 0, started, startedArgs ?? [])) != "claude" || startedArgs is [var first, ..] && BeginsNothing.Contains(first)) return;
        if (WhyNot(its, cwd) is { } why) throw new ClaudeAccountNotMountedException(started, why);
    }

    private static readonly HashSet<string> BeginsNothing = ["auth", "setup-token", "--version", "-v", "--help", "-h"];

    private static bool IsIn(string folder, string path) => path.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>The unit's name in the marker. It goes into a command a person runs, so nothing but such a name is taken.</summary>
    private static string? UnitIn(string projects)
    {
        try
        {
            var path = Path.Combine(projects, Marker);
            return FileFacts.Of(path) is { IsFile: true, Size: <= MaxMarkerBytes } && Unit().Match(File.ReadAllText(path)) is { Success: true } said ? said.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [GeneratedRegex(@"systemctl start '([A-Za-z0-9:_.\\@-]{1,255}\.mount)'", RegexOptions.CultureInvariant)]
    private static partial Regex Unit();
}

/// <summary>A claude was not started because its account's conversations are not there (<see cref="ClaudeAccountMount"/>). The message is fixed text with the account's and the unit's name.</summary>
internal sealed class ClaudeAccountNotMountedException(string command, string message) : ExecutableNotFoundException(command, "account-not-mounted", message);
