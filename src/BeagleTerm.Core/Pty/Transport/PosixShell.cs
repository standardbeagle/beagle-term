namespace BeagleTerm.Pty.Transport;

/// <summary>Quoting for the POSIX shells the WSL and SSH scripts run in.</summary>
public static class PosixShell
{
    /// <summary>Single-quotes a value so the shell takes it literally, however odd its characters.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>
    /// A destination directory expression: <c>~</c> and <c>~/x</c> expand through <c>$HOME</c>
    /// (a quoted tilde would be a literal directory named <c>~</c>); anything else is quoted whole.
    /// </summary>
    public static string DirectoryExpression(string dir)
    {
        if (dir == "~") return "\"$HOME\"";
        if (dir.StartsWith("~/", StringComparison.Ordinal)) return "\"$HOME\"/" + Quote(dir[2..]);
        return Quote(dir);
    }
}
