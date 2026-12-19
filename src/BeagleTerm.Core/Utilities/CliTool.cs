namespace BeagleTerm.Utilities;

/// <summary>
/// BeagleTerm's command-line tool: <c>bctl</c> (pronounced "beagle control", or "B control"). It ships
/// beside the app and in every host payload, and the daemon puts that directory on every terminal's
/// PATH. <see cref="LegacyName"/> is the name it had before: a compatibility shim of that name, beside
/// it, runs bctl for the hooks, MCP registrations and scripts that still call it.
/// </summary>
public static class CliTool
{
    /// <summary>The tool's name, as typed: <c>bctl</c>.</summary>
    public const string Name = "bctl";

    /// <summary>The tool's old name. Only its shim answers to it; nothing new is written with it.</summary>
    public const string LegacyName = "beaglectl";

    /// <summary>The tool's file name on this OS (<c>bctl.exe</c> on Windows).</summary>
    public static string FileName => OperatingSystem.IsWindows() ? Name + ".exe" : Name;

    /// <summary>The shim's file name on this OS.</summary>
    public static string LegacyFileName => OperatingSystem.IsWindows() ? LegacyName + ".exe" : LegacyName;

    /// <summary>
    /// Whether a program name (a file name or path, with or without <c>.exe</c>) is the tool under
    /// either name: the shim runs bctl, so what is true of one is true of the other.
    /// </summary>
    public static bool IsToolName(string? program)
    {
        if (string.IsNullOrWhiteSpace(program)) return false;
        var name = program[(program.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return string.Equals(name, Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, LegacyName, StringComparison.OrdinalIgnoreCase);
    }
}
