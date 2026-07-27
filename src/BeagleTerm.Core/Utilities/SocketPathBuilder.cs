namespace BeagleTerm.Utilities;

/// <summary>
/// Builds Unix domain socket paths using XDG_RUNTIME_DIR with UID fallback.
/// Centralises the socket path logic shared by TerminalSocket, ControlSocket, and SessionServer.
/// </summary>
public static class SocketPathBuilder
{
    /// <summary>
    /// Returns the base directory for beagle-term Unix domain sockets.
    /// Uses <c>$XDG_RUNTIME_DIR/beagle-term</c> when available, otherwise
    /// falls back to <c>{TempPath}/beagle-term-{UID|UserName}</c>.
    /// </summary>
    private static string GetBaseDir()
    {
        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(xdgRuntime) && Directory.Exists(xdgRuntime))
        {
            return Path.Combine(xdgRuntime, "beagle-term");
        }

        var uid = Environment.GetEnvironmentVariable("UID")
            ?? Environment.UserName;
        return Path.Combine(Path.GetTempPath(), $"beagle-term-{uid}");
    }

    /// <summary>
    /// Builds the full path for a named Unix domain socket.
    /// </summary>
    /// <param name="socketName">Socket filename without extension (e.g. "control", "session-server", or a session ID).</param>
    public static string Build(string socketName)
    {
        return Path.Combine(GetBaseDir(), $"{socketName}.sock");
    }
}
