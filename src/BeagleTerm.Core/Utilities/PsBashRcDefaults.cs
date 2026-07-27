namespace BeagleTerm.Utilities;

/// <summary>
/// Resolves the configured default <c>.psbashrc</c> content on the GUI host. This content is
/// pushed into a session created on a machine that has no <c>~/.psbashrc</c> of its own
/// (see <c>PowerShellHost.SourcePsBashRc</c>, where the target machine's own file still wins).
///
/// The mode/path come from the user's settings (persisted via <c>ui:pref</c>):
/// <c>settings.psbashrc.mode</c> ∈ {none, home, path} and <c>settings.psbashrc.path</c>.
/// </summary>
public static class PsBashRcDefaults
{
    public const string ModeKey = "settings.psbashrc.mode";
    public const string PathKey = "settings.psbashrc.path";

    /// <summary>
    /// Upper bound on a default rc file. The content crosses the session bridge as a JSON
    /// string on every <c>sm.connect</c>, so a misconfigured multi-MB file (the <c>path</c>
    /// mode can point anywhere) would bloat every connection or blow the RPC frame. A real
    /// rc is a few lines; 256&#160;KB is generous. Over the bound we warn-and-skip.
    /// </summary>
    public const long MaxBytes = 256 * 1024;

    /// <summary>
    /// Reads the configured default rc content, or null when there is none / it can't be read.
    /// All failures are swallowed: a default rc is a convenience, never a hard requirement.
    /// </summary>
    /// <param name="mode"><c>none</c> (no default), <c>home</c> (this host's ~/.psbashrc), or <c>path</c>.</param>
    /// <param name="path">File path when <paramref name="mode"/> is <c>path</c>.</param>
    public static string? ResolveContent(string? mode, string? path)
    {
        try
        {
            switch (mode)
            {
                case "home":
                    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    var homeRc = System.IO.Path.Combine(home, ".psbashrc");
                    return ReadBounded(homeRc);

                case "path":
                    return !string.IsNullOrWhiteSpace(path) ? ReadBounded(path) : null;

                default: // "none" or unset
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads <paramref name="filePath"/>, or null when it is missing or exceeds <see cref="MaxBytes"/>.
    /// An over-bound file is skipped (with a warning) rather than truncated — a half rc is worse
    /// than no rc.
    /// </summary>
    private static string? ReadBounded(string filePath)
    {
        var info = new System.IO.FileInfo(filePath);
        if (!info.Exists) return null;
        if (info.Length > MaxBytes)
        {
            Console.Error.WriteLine(
                $"[ps-bash] default .psbashrc '{filePath}' is {info.Length} bytes "
                + $"(over the {MaxBytes}-byte limit); skipping.");
            return null;
        }
        return System.IO.File.ReadAllText(filePath);
    }
}
