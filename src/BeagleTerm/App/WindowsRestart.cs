using System.Runtime.InteropServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// Asks Windows to open BeagleTerm again after a restart it does itself (an update), and at the next sign-in when the user has
/// "Automatically save my restartable apps" on (docs/design/windows-local-persistence.md §6.3). Windows keeps the request only
/// while this process runs, so a window the user closed stays closed. It needs no rights and adds no startup entry.
/// </summary>
internal static class WindowsRestart
{
    /// <summary>A crash has its own dialog, with its own Try again; Windows starting a second window beside it helps nobody.</summary>
    internal const uint NotAfterACrash = 1;

    /// <summary>
    /// Only the window the user gets from the Start menu. Windows starts the program without this process's environment, so a
    /// named instance would come back as the ordinary one, on the wrong data.
    /// </summary>
    internal static bool Applies(bool defaultInstance, string? devUrl) => defaultInstance && devUrl is null;

    /// <summary>
    /// Registers with no arguments: the desktops come back from their record, and an <c>--open</c> repeated would add one.
    /// Never fatal; a refusal is logged.
    /// </summary>
    public static bool Register(string? devUrl)
    {
        if (!OperatingSystem.IsWindows() || !Applies(BeagleTermPaths.IsDefaultInstance, devUrl)) return false;
        try
        {
            var result = RegisterApplicationRestart("", NotAfterACrash);
            DiagnosticLog.Log(result == 0
                ? "[WindowsRestart] Windows will reopen this window after an update restart"
                : $"[WindowsRestart] Windows refused to reopen this window after a restart (0x{result:x8})");
            return result == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            DiagnosticLog.Log($"[WindowsRestart] not available: {ex.GetType().Name}");
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string commandLine, uint flags);
}
