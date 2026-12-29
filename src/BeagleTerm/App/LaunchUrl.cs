using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

/// <summary>
/// <c>BeagleTerm.exe --open ssh://user@host</c>: start the window with a terminal on that host.
/// The page already opens a host from <c>?auto-session=&lt;uri&gt;</c>, so the launch argument only
/// has to put that query on the URL the window loads.
/// </summary>
public static class LaunchUrl
{
    // A scheme the page can open as a session. Anything else is refused rather than passed on: the
    // page would turn an unknown scheme into an error tab, and a launch argument is not the place
    // to learn that.
    private static readonly string[] Schemes = { "wsl", "ssh", "workspace", MoshTransportConfig.Scheme };

    /// <summary>The host URI to open, or null when the argument is absent or not an openable host.</summary>
    public static string? ValidOpenUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        var at = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (at <= 0 || at + 3 >= trimmed.Length) return null;
        var scheme = trimmed[..at];
        if (!Schemes.Contains(scheme, StringComparer.OrdinalIgnoreCase)) return null;
        // The session connect refuses ssh:// (raw PTY only, no session server); the host form that
        // has one is workspace://. Rewrite so the documented `--open ssh://user@host` opens a tab.
        return scheme.Equals("ssh", StringComparison.OrdinalIgnoreCase) ? "workspace" + trimmed[at..] : trimmed;
    }

    /// <summary>The page URL with the host to open; the page's own query, if any, is kept.</summary>
    public static Uri WithOpen(Uri page, string? openUri)
    {
        var valid = ValidOpenUri(openUri);
        if (valid is null) return page;
        var builder = new UriBuilder(page);
        var existing = builder.Query.TrimStart('?');
        var add = "auto-session=" + Uri.EscapeDataString(valid);
        builder.Query = existing.Length == 0 ? add : existing + "&" + add;
        return builder.Uri;
    }
}
