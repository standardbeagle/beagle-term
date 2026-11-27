using System.Diagnostics;

namespace BeagleTerm.App.Browser;

/// <summary>
/// Opens an address in the user's own browser — the one their sign-ins and passkeys live in.
///
/// <para>
/// Handing the address to the shell (<c>UseShellExecute</c>) is not that on every machine. On Linux
/// .NET runs <c>xdg-open</c>, which consults <c>$BROWSER</c> first — and a window started from a
/// BeagleTerm terminal (the dev backend always is) inherits <c>$BROWSER=…/beaglectl</c>, the
/// terminals' way of sending a page TO this window (<c>PtyEnvironment.SetBrowser</c>). "Open in
/// system browser" then came straight back into BeagleTerm. So the browser is found, not assumed:
/// </para>
/// <list type="bullet">
/// <item>Windows: the shell (<c>ShellExecute</c>), which knows the user's default browser and how it
/// wants to be started.</item>
/// <item>macOS: <c>open</c>.</item>
/// <item>Linux: <c>xdg-open</c> (else <c>gio open</c>, <c>sensible-browser</c>, <c>x-www-browser</c>),
/// with a <c>$BROWSER</c> that leads back into BeagleTerm removed from its environment; on WSL with
/// no desktop, <c>wslview</c>, which hands the page to the Windows browser.</item>
/// </list>
/// The address is always one <see cref="BrowserMessageHandler.ExternalUrl"/> re-serialized: an
/// absolute http(s) URI with quotes and spaces escaped, so nothing in it can split an argument.
/// </summary>
internal static class SystemBrowser
{
    public static void Open(string url)
    {
        // Windows: the shell's own lookup (ShellExecute, what `start "" <url>` does). It reads the
        // default browser where Windows actually keeps it (Windows 11 moved it to UserChoiceLatest)
        // and launches it the way it registered (`--single-argument %1`). A hand-rolled registry
        // lookup got both wrong — Edge instead of the chosen Chrome, and an address wrapped in quote
        // marks. Nothing here consults $BROWSER, so there is no way back into this window to close.
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            Start("open", url, sanitize: false);
            return;
        }

        foreach (var (opener, prefix) in LinuxOpeners())
        {
            if (FindOnPath(opener) is not { } path) continue;
            Start(path, url, sanitize: true, prefix);
            return;
        }
        throw new InvalidOperationException("No program to open a web browser was found (xdg-open, gio, sensible-browser, x-www-browser)");
    }

    private static IEnumerable<(string Opener, string? Prefix)> LinuxOpeners()
    {
        // WSL without a Linux desktop: the user's browser is the Windows one.
        if (IsWsl() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            yield return ("wslview", null);
        yield return ("xdg-open", null);
        yield return ("gio", "open");
        yield return ("sensible-browser", null);
        yield return ("x-www-browser", null);
        if (IsWsl()) yield return ("wslview", null);
    }

    private static void Start(string fileName, string url, bool sanitize, string? prefix = null)
    {
        var psi = new ProcessStartInfo(fileName) { UseShellExecute = false };
        if (prefix is not null) psi.ArgumentList.Add(prefix);
        psi.ArgumentList.Add(url);
        if (sanitize && LeadsBackHere(psi.Environment.TryGetValue("BROWSER", out var b) ? b : null))
            psi.Environment.Remove("BROWSER");
        using var process = Process.Start(psi);
    }

    /// <summary>
    /// True for a <c>$BROWSER</c> that would hand the page back to this window: BeagleTerm's
    /// <c>beaglectl</c> (by name, in any of the colon-separated entries xdg-open tries in order).
    /// </summary>
    internal static bool LeadsBackHere(string? browser)
    {
        if (string.IsNullOrWhiteSpace(browser)) return false;
        foreach (var entry in browser.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var first = entry.Split(' ', 2)[0];
            // Either separator, on any OS: the value may name a Windows path.
            var name = first[(first.LastIndexOfAny(['/', '\\']) + 1)..];
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (string.Equals(name, "beaglectl", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsWsl()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WSL_DISTRO_NAME"))) return true;
        try { return File.ReadAllText("/proc/sys/kernel/osrelease").Contains("microsoft", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
