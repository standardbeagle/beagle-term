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
    /// <summary>
    /// RESTART_NO_CRASH and RESTART_NO_HANG. A crash has its own dialog, with its own Try again, and a window the user ended
    /// because it hung was ended on purpose; Windows starting another one helps nobody.
    /// </summary>
    internal const uint NotAfterACrashOrHang = 1 | 2;

    /// <summary>
    /// Only the window the user gets from the Start menu: the installed program, not a build run from its output or through
    /// <c>dotnet</c>. Windows starts the program without this process's environment, so a named instance would come back as the
    /// ordinary one, on the wrong data.
    /// </summary>
    internal static bool Applies(bool defaultInstance, string? devUrl, string? program, string appFolder) =>
        defaultInstance && devUrl is null && ServerImage.IsInstall(appFolder)
        && string.Equals(program, Path.Combine(appFolder, "BeagleTerm.exe"), StringComparison.OrdinalIgnoreCase);

    public static bool Register(string? devUrl) =>
        OperatingSystem.IsWindows() && Applies(BeagleTermPaths.IsDefaultInstance, devUrl, Environment.ProcessPath, AppContext.BaseDirectory)
        && Ask();

    /// <summary>
    /// Registers with nothing but who starts it (<see cref="WindowStart"/>): the desktops come back from their record, and an
    /// <c>--open</c> repeated would add one.
    /// Never fatal; a refusal is logged.
    /// </summary>
    internal static bool Ask()
    {
        try
        {
            var result = RegisterApplicationRestart(WindowStart.AfterRestart, NotAfterACrashOrHang);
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
