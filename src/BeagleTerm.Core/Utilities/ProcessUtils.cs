using System.Diagnostics;

namespace BeagleTerm.Utilities;

/// <summary>
/// Shared process and KDL-serialisation helpers used by session and desktop registries.
/// </summary>
public static class ProcessUtils
{
    /// <summary>
    /// Returns true if a process with the given PID is still running.
    /// </summary>
    public static bool IsProcessAlive(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            // Process does not exist
            return false;
        }
        catch (InvalidOperationException)
        {
            // Process has exited
            return false;
        }
    }

    /// <summary>
    /// Escapes a string value for safe embedding in KDL files.
    /// Handles backslashes, double-quotes, newlines, and tabs.
    /// </summary>
    public static string EscapeKdl(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t");
    }
}
