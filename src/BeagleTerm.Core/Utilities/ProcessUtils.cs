namespace BeagleTerm.Utilities;

/// <summary>
/// The KDL-serialisation helper.
/// </summary>
public static class ProcessUtils
{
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
