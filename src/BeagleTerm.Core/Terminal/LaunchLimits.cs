namespace BeagleTerm.Terminal;

/// <summary>
/// How long a terminal's command line may be. One bound, held where a terminal is started and where it is kept with
/// its desktop: a shorter one in the second place let a terminal start and work, and lost it at the next reload.
/// It is what an operating system starts by default (Linux 2 MiB in all, macOS 1 MiB, Windows 32,767 characters), so
/// it refuses nothing that could have run, and still bounds what one caller can have stored.
/// </summary>
public static class LaunchLimits
{
    public const int MaxCommandLineChars = 2 * 1024 * 1024;

    /// <summary>Counted as a command line is: every argument and what separates it from the one before.</summary>
    public static bool Fits(string? command, IEnumerable<string>? args)
    {
        long length = command?.Length ?? 0;
        foreach (var arg in args ?? [])
            if ((length += arg.Length + 1L) > MaxCommandLineChars) return false;
        return length <= MaxCommandLineChars;
    }
}
