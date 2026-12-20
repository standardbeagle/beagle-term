using System.Runtime.InteropServices;
using BeagleTerm.App;

namespace BeagleTerm.Web;

/// <summary>
/// Why this web host ends, in its log. Two hosts disappeared with no last word: a crash went to a stderr nobody
/// keeps, and a signal left nothing at all. Every way out this process can see now writes a line before it goes, and
/// one that nobody asked for is said in web.json too (<see cref="WebHostLock.EndedByItself"/>), where the window
/// reads it. A log that just breaks off therefore means it was ended from outside (SIGKILL, Task Manager, a kill by
/// the system) or the computer went down.
/// </summary>
internal static class WebHostEnd
{
    /// <summary>The lock of the host this process runs, while it runs.</summary>
    public static WebHostLock? Lock { get; set; }

    /// <summary>Registers the handlers; <paramref name="stop"/> is the clean stop. Dispose to remove the signal ones.</summary>
    public static IDisposable Watch(Action stop)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crashed(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Not fatal: nothing awaited the task, and the host goes on.
            DiagnosticLog.Log($"[WebHost] a background task failed and nobody awaited it: {e.Exception}");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DiagnosticLog.Log($"[WebHost] process exit (code {Environment.ExitCode})");

        return new Registrations(
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                // On Windows this is the system shutting down, not a stop: the host is to come back with the window.
                if (OperatingSystem.IsWindows()) EndedByItself("the computer was shut down");
                ctx.Cancel = true;
                Stop("SIGTERM", stop);
            }),
            PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx =>
            {
                // It runs on its own, so a terminal that closes does not end it. Windows ends a process whose
                // console closed whatever the answer is.
                ctx.Cancel = true;
                if (OperatingSystem.IsWindows()) EndedByItself("its console window was closed");
                else DiagnosticLog.Log("[WebHost] SIGHUP (its terminal or session closed): going on");
            }));
    }

    /// <summary>A stop somebody asked for: says which, then stops.</summary>
    public static void Stop(string how, Action stop)
    {
        DiagnosticLog.Log($"[WebHost] stopping: {how}");
        stop();
    }

    internal static void Crashed(Exception? ex)
    {
        DiagnosticLog.Log($"[WebHost] crashed: {ex?.ToString() ?? "unknown error"}");
        // The type only: web.json is shown in Settings, and a message can carry a path or an address.
        EndedByItself($"it crashed ({ex?.GetType().Name ?? "unknown error"}); its log has the details");
    }

    private static void EndedByItself(string reason)
    {
        DiagnosticLog.Log($"[WebHost] ending: {reason}");
        Lock?.EndedByItself(reason);
        DiagnosticLog.FlushNow();
    }

    private sealed class Registrations(params IDisposable[] all) : IDisposable
    {
        public void Dispose()
        {
            foreach (var r in all) r.Dispose();
        }
    }
}
