namespace BeagleTerm.Utilities;

/// <summary>
/// E2E only: the shells a session daemon starts skip the user's profile and rc files.
///
/// <para>
/// A test box's own shell setup is not part of what a run tests, and it is not controlled by it.
/// A Windows E2E box's pwsh profile ran <c>conda init</c>, about 13s on every pwsh start, and specs
/// timed out waiting for a prompt. Typing <c>-NoProfile</c> in each spec covers only the pwsh a spec
/// names; the daemon's default shell, a bash, and every shell on a WSL or SSH fixture host still read
/// <c>$PROFILE</c>, <c>~/.bashrc</c> and <c>~/.profile</c>. So the daemon adds the flags itself, at
/// the one point where every terminal becomes an executable and an argv.
/// </para>
/// <para>
/// <c>scripts/start-backend-e2e.ps1</c> sets <see cref="Variable"/>. The local daemon inherits it from
/// the backend; a WSL or SSH daemon is launched with it (<c>RemoteHostLayout.WithInstance</c>).
/// <b>Never on the default instance</b>, whatever the variable says: those are a real user's shells.
/// Only what is started changes. The recorded command and arguments a restart replays stay as asked.
/// </para>
/// </summary>
public static class MinimalShells
{
    /// <summary>Set to <c>1</c> by <c>scripts/start-backend-e2e.ps1</c>.</summary>
    public const string Variable = "BEAGLE_E2E_MINIMAL_SHELLS";

    /// <summary>Whether shells start minimal: the variable is <c>1</c> and this is not the default instance.</summary>
    public static bool IsOn(string? flag, bool isDefaultInstance) => flag == "1" && !isDefaultInstance;

    /// <summary>
    /// The <c>env</c> word a remote daemon launch carries so the host's daemon decides the same way,
    /// or null when shells are not minimal here.
    /// </summary>
    public static string? LaunchAssignment(string? flag, bool isDefaultInstance) =>
        IsOn(flag, isDefaultInstance) ? Variable + "=1" : null;

    /// <summary>
    /// The argv a shell is started with when shells are minimal. Every flag goes FIRST, which is
    /// safe for any invocation, <c>-c</c> and a script file included: pwsh takes
    /// <c>-NoProfile</c> before <c>-Command</c>/<c>-File</c>, bash requires its long options before
    /// any single-letter one, and zsh's <c>-f</c> is an ordinary leading option.
    /// <list type="bullet">
    /// <item><c>pwsh</c>, <c>powershell</c>: <c>-NoProfile</c>.</item>
    /// <item><c>bash</c>: <c>--noprofile --norc</c>.</item>
    /// <item><c>zsh</c>: <c>-f</c> (no rc files beyond <c>/etc/zshenv</c>, which zsh always reads).</item>
    /// </list>
    /// Any path, with or without <c>.exe</c>. A flag already given (anywhere, case-insensitively for
    /// pwsh) is not added twice. Every other executable is returned unchanged.
    /// </summary>
    public static (string Executable, string[] Args) Apply(string executable, string[]? args)
    {
        var argv = args ?? [];
        string[] missing = ShellName(executable) switch
        {
            "pwsh" or "powershell" => argv.Any(IsPwshNoProfile) ? [] : ["-NoProfile"],
            "bash" => [.. new[] { "--noprofile", "--norc" }.Where(f => !argv.Contains(f, StringComparer.Ordinal))],
            "zsh" => argv.Any(a => a is "-f" or "--no-rcs" or "--norcs") ? [] : ["-f"],
            _ => [],
        };
        return missing.Length == 0 ? (executable, argv) : (executable, [.. missing, .. argv]);
    }

    /// <summary>The lower-cased file name without a directory or <c>.exe</c>, for either separator.</summary>
    internal static string ShellName(string executable)
    {
        var name = executable[(executable.LastIndexOfAny(['/', '\\']) + 1)..].ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    /// <summary>
    /// <c>-NoProfile</c> as PowerShell parses it: any case, <c>-</c>, <c>--</c> or <c>/</c>, and any unambiguous
    /// abbreviation (<c>-nop</c> and longer; <c>-no</c> could be <c>-NoLogo</c>).
    /// </summary>
    private static bool IsPwshNoProfile(string arg)
    {
        if (arg.Length < 2 || (arg[0] != '-' && arg[0] != '/')) return false;
        var name = (arg[0] == '/' ? arg[1..] : arg.TrimStart('-')).ToLowerInvariant();
        return name.Length >= 3 && "noprofile".StartsWith(name, StringComparison.Ordinal);
    }
}
