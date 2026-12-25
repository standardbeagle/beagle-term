using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// Whether a command line only opens a shell. Opening one again does nothing; anything else is a command, which only the
/// user may start again. So an argument nobody listed here makes it a command: the wrong guess must be the harmless one.
/// </summary>
internal static class PlainShell
{
    private static readonly HashSet<string> Posix = new(StringComparer.OrdinalIgnoreCase)
        { "sh", "bash", "dash", "zsh", "fish", "ksh", "ash", "ps-bash" };
    private static readonly HashSet<string> PosixFlags = new(StringComparer.Ordinal)
        { "-l", "--login", "-i", "--interactive", "-il", "-li", "--noprofile", "--norc", "--posix", "--no-rcs" };

    private static readonly HashSet<string> PowerShellFlags = new(StringComparer.OrdinalIgnoreCase)
        { "-NoLogo", "-NoExit", "-NoProfile", "-nop", "-Login", "-l", "-Interactive", "-i", "-Sta", "-Mta", "-NoProfileLoadTime" };
    private static readonly HashSet<string> PowerShellValued = new(StringComparer.OrdinalIgnoreCase)
        { "-ExecutionPolicy", "-ep", "-WorkingDirectory", "-wd" };

    private static readonly HashSet<string> CmdFlags = new(StringComparer.OrdinalIgnoreCase) { "/d", "/q", "/a", "/u" };

    private static readonly HashSet<string> WslFlags = new(StringComparer.Ordinal) { "~" };
    private static readonly HashSet<string> WslValued = new(StringComparer.Ordinal) { "-d", "--distribution", "-u", "--user", "--cd" };

    private static readonly HashSet<string> None = new(StringComparer.Ordinal);

    internal static bool Is(string? command, IReadOnlyList<string>? args)
    {
        // A login shell's own name starts with a dash ("-bash").
        var program = ActivityClassifier.ProgramName(command)?.TrimStart('-').ToLowerInvariant();
        var (flags, valued) = program switch
        {
            null or "" => (null, None),
            "pwsh" or "powershell" => (PowerShellFlags, PowerShellValued),
            "cmd" => (CmdFlags, None),
            "wsl" => (WslFlags, WslValued),
            _ when Posix.Contains(program) => (PosixFlags, None),
            _ => ((HashSet<string>?)null, None),
        };
        if (flags is null) return false;
        for (var i = 0; i < (args?.Count ?? 0); i++)
        {
            if (flags.Contains(args![i])) continue;
            if (!valued.Contains(args[i]) || ++i >= args.Count) return false;
        }
        return true;
    }
}
