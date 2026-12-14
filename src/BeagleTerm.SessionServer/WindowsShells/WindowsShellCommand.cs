namespace BeagleTerm.SessionServer.WindowsShells;

/// <summary>
/// The command names a Windows shell is asked for by: <c>windows:pwsh</c>, <c>windows:powershell</c>,
/// <c>windows:cmd</c>, <c>windows:ps-bash</c>.
///
/// <para>
/// A name the daemon resolves, not a path a client found. It is what a tile, a desktop record and a
/// restart keep, so every start — the first and every later one — looks for the program again, checks
/// whose shell it would be, and maps the folder (<see cref="WindowsShellHost.ResolveAsync"/>). It goes
/// wherever a command goes: <c>/x</c>, <c>/tile</c>, <c>process.spawn</c>, <c>pane.split</c>,
/// <c>beaglectl op start</c>, the MCP tools.
/// </para>
/// </summary>
internal static class WindowsShellCommand
{
    public const string Prefix = "windows:";

    public const string Pwsh = Prefix + "pwsh";
    public const string WindowsPowerShell = Prefix + "powershell";
    public const string Cmd = Prefix + "cmd";
    public const string PsBash = Prefix + "ps-bash";

    /// <summary>Every shell offered, in the order a picker lists them, with the name a person knows it by.</summary>
    public static readonly IReadOnlyList<(string Command, string Name)> All =
    [
        (Pwsh, "PowerShell 7"),
        (WindowsPowerShell, "Windows PowerShell 5.1"),
        (Cmd, "Command Prompt"),
        (PsBash, "PowerShell 7 with bash commands"),
    ];

    /// <summary>Whether a command asks for a Windows shell (known or not): never looked up on PATH.</summary>
    public static bool Is(string? command) => command?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The shell's name, or null for a command that names none of <see cref="All"/>.</summary>
    public static string? NameOf(string? command) =>
        All.FirstOrDefault(s => string.Equals(s.Command, command, StringComparison.OrdinalIgnoreCase)).Name;

    /// <summary>What a terminal running it is called: <c>PowerShell 7 (Windows · DEVBOX)</c>.</summary>
    public static string? TitleOf(string? command, string? computer = null, bool elevated = false) =>
        NameOf(command) is not { } name ? null
        : $"{(elevated ? "Administrator: " : "")}{name} (Windows{(string.IsNullOrEmpty(computer) ? "" : " · " + computer)})";
}

/// <summary>
/// A Windows shell that cannot be started here. The message is fixed text (the reason and what to do),
/// safe to send to a client, like <see cref="ExecutableNotFoundException"/>'s.
/// </summary>
internal sealed class WindowsShellUnavailableException(string command, WindowsUnavailable why)
    : ExecutableNotFoundException(command, why.Reason, why.Fix is null ? why.Message : $"{why.Message} {why.Fix}");

/// <summary>Why a Windows shell is not available: a word for programs, a sentence, and what to do about it.</summary>
internal sealed record WindowsUnavailable(string Reason, string Message, string? Fix = null);
