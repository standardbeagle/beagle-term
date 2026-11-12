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

    /// <summary>The platform this GUI runs on, as <see cref="ForHost"/> reads it.</summary>
    public static string CurrentPlatform =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>
    /// What a session host does with the default rc it was sent: <see cref="Content"/> to source
    /// when the host has no <c>~/.psbashrc</c> of its own, or null with <see cref="Skipped"/>
    /// saying why it was withheld (fixed text: it is shown to the user).
    /// </summary>
    public readonly record struct HostDecision(string? Content, string? Skipped);

    /// <summary>
    /// Whether a default rc applies to a host. The <c>home</c> mode sends the GUI machine's OWN
    /// <c>~/.psbashrc</c>, and a Windows one is written for Windows — <c>C:\</c> paths, Windows
    /// tools, <c>eval "$(fnm env)"</c> for a Windows fnm — so it is not applied to a Unix host, or
    /// the reverse. It used to be: a WSL distro with no rc of its own ran the Windows one, and its
    /// aliases spawned programs the distro never had (<c>cdsp</c> → <c>env … claude</c> →
    /// <c>/usr/bin/env: 'claude': No such file or directory</c>). A file the user chose for remote
    /// hosts (<c>path</c>) is still applied anywhere: that choice was deliberate. A request that
    /// does not say where its rc came from (an older GUI) is applied as before.
    /// </summary>
    /// <param name="content">The default rc's content, or null.</param>
    /// <param name="origin">The setting's mode it was resolved from: <c>home</c> or <c>path</c>.</param>
    /// <param name="sourcePlatform">The GUI's <see cref="CurrentPlatform"/>.</param>
    /// <param name="hostIsWindows">Whether the host the session runs on is Windows.</param>
    public static HostDecision ForHost(string? content, string? origin, string? sourcePlatform, bool hostIsWindows)
    {
        if (string.IsNullOrEmpty(content)) return new HostDecision(null, null);
        if (origin == "home" && sourcePlatform is not null
            && string.Equals(sourcePlatform, "windows", StringComparison.Ordinal) != hostIsWindows)
        {
            var from = sourcePlatform == "windows" ? "Windows" : "Unix";
            var to = hostIsWindows ? "Windows" : "Linux";
            return new HostDecision(null,
                $"The default .psbashrc is your {from} machine's ~/.psbashrc, which is not applied on a {to} host. " +
                "Create ~/.psbashrc on this host, or choose a file for remote hosts in Settings.");
        }
        return new HostDecision(content, null);
    }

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
