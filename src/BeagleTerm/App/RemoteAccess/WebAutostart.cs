using Microsoft.Win32;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// The web host's start-at-log-in entries (<c>beaglectl web start --at-login</c>, tools/beaglectl/web_autostart*.go):
/// values in the user's own Run key, <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>, named
/// <c>BeagleTermWeb</c> for the default instance and <c>BeagleTermWeb-&lt;instance&gt;</c> for a named one. HKCU
/// needs no elevation, and the uninstaller removes them (<see cref="RemoveAll"/>, Velopack's before-uninstall
/// hook) so an uninstalled app leaves nothing that tries to start at the next log-in.
/// </summary>
internal static class WebAutostart
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "BeagleTermWeb";

    /// <summary>The Run value name for an instance. Mirrors beaglectl's <c>webAutostartName</c>.</summary>
    public static string NameFor(string instance) =>
        string.IsNullOrEmpty(instance) || instance == "default" ? ValueName : $"{ValueName}-{instance}";

    /// <summary>True for every name <see cref="NameFor"/> can produce, and nothing else in the Run key.</summary>
    public static bool IsOurs(string valueName) =>
        valueName == ValueName || valueName.StartsWith(ValueName + "-", StringComparison.Ordinal);

    /// <summary>
    /// Removes every web host entry under <paramref name="runKey"/> (HKCU). Returns the names removed. Never
    /// throws: it runs in an uninstall hook.
    /// </summary>
    public static IReadOnlyList<string> RemoveAll(string runKey = RunKey)
    {
        var removed = new List<string>();
        if (!OperatingSystem.IsWindows()) return removed;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
            if (key is null) return removed;
            foreach (var name in key.GetValueNames().Where(IsOurs))
            {
                key.DeleteValue(name, throwOnMissingValue: false);
                removed.Add(name);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            DiagnosticLog.Log($"[WebAutostart] could not remove the log-in entries: {ex.GetType().Name}");
        }
        return removed;
    }
}
