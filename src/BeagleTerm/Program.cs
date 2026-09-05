using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using BeagleTerm.App;
using BeagleTerm.Store;

namespace BeagleTerm;

public static class Program
{
    /// <summary>
    /// A startup crash in a WinExe has no console to print to, so writing to stderr and exiting
    /// left the user with a window that never appeared and no explanation. This tells them.
    /// </summary>
    internal static class StartupCrash
    {
        private const uint MB_OK = 0x0;
        private const uint MB_ICONERROR = 0x10;
        private const uint MB_SETFOREGROUND = 0x10000;
        private const uint MB_TOPMOST = 0x40000;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        /// <summary>
        /// The text a user sees. Only <see cref="SessionStoreSchemaTooNewException"/> carries a
        /// message written to be shown as-is (two version numbers and what to do about them);
        /// anything else gets a generic line, and the full exception goes to the crash log.
        /// </summary>
        internal static string BuildMessage(Exception ex, string crashLogPath)
        {
            var reason = ex switch
            {
                SessionStoreSchemaTooNewException tooNew => tooNew.Message,
                _ => $"BeagleTerm could not start ({ex.GetType().Name})."
            };
            return $"{reason}\n\nDetails were written to:\n{crashLogPath}";
        }

        /// <summary>
        /// Shows the message where the user will see it: a native message box on Windows (there
        /// is no console), stderr elsewhere. Never throws — this runs inside the crash handler.
        /// </summary>
        internal static void Report(Exception ex, string crashLogPath)
        {
            var text = BuildMessage(ex, crashLogPath);
            try
            {
                if (OperatingSystem.IsWindows())
                    ShowMessageBox(text);
                else
                    Console.Error.WriteLine(text);
            }
            catch
            {
                // Best effort: the crash log is already on disk.
            }
        }

        [SupportedOSPlatform("windows")]
        private static void ShowMessageBox(string text) =>
            MessageBoxW(IntPtr.Zero, text, "BeagleTerm", MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        // FIRST, before Photino, the WebView, or any message pump: take this process's console and
        // hide it. Creating a local PTY allocates one in-process, and in a shell-launched GUI that
        // allocation produces a briefly visible console window. See HiddenConsole.
        if (OperatingSystem.IsWindows())
            HiddenConsole.ClaimHidden();

        // The try/catch below sees only what Run() throws synchronously. The common WinExe crash
        // is on another thread — a Photino callback, a thread-pool continuation, a faulted task
        // nobody awaited — and those used to end the process with no dialog and no crash.log.
        // Same dialog, same log, for every route out.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ReportCrash(e.ExceptionObject as Exception ?? new Exception($"Unhandled: {e.ExceptionObject}"),
                exitProcess: false); // the runtime terminates after this handler returns
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Logged and shown, but not fatal: since .NET 4.5 an unobserved task exception does
            // not crash the process, and turning it into one would be a regression.
            ReportCrash(e.Exception, exitProcess: false);
            e.SetObserved();
        };

        try
        {
            Run(args);
        }
        catch (Exception ex)
        {
            ReportCrash(ex, exitProcess: true);
        }
    }

    private static int _crashReported;

    /// <summary>
    /// Writes the crash log and shows the crash dialog once. Re-entrant and idempotent: the
    /// unhandled-exception hook and the Run() catch can both fire for the same failure, and a
    /// second dialog on top of the first helps nobody.
    /// </summary>
    private static void ReportCrash(Exception ex, bool exitProcess)
    {
        if (Interlocked.Exchange(ref _crashReported, 1) != 0)
        {
            if (exitProcess) Environment.Exit(1);
            return;
        }

        var crashLog = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "beagle-term", "crash.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(crashLog)!);
            File.WriteAllText(crashLog, $"{DateTime.UtcNow:O}\n{ex}");
        }
        catch
        {
            // The report below still names the path; the user learns where it SHOULD be.
        }

        // A WinExe has no console, so stderr alone is invisible: a schema-too-new database
        // (dev tree and installed app sharing sessions.db) used to look like "the app does
        // not open". Show it, then exit.
        StartupCrash.Report(ex, crashLog);
        Console.Error.WriteLine($"BeagleTerm crashed: {ex.Message}");
        Console.Error.WriteLine($"Full log: {crashLog}");
        if (exitProcess) Environment.Exit(1);
    }

    private static void Run(string[] args)
    {
        // PowerShell SDK's PSSnapInReader resolves PSHOME via registry/assembly location.
        // When hosted outside pwsh.exe, this fails. Point it at our app directory
        // where System.Management.Automation.dll and modules live.
        //
        // Unconditionally, like the SessionServer does: an inherited PSHOME (a dev script that
        // pointed it at the installed pwsh, or a shell launched from pwsh itself) made the dev
        // backend load a DIFFERENT module set than the shipped app, so dev and prod were never
        // running the same PowerShell. The SDK next to this binary is the only correct answer.
        Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);

        if (HasFlag(args, "--dev-server"))
        {
            var port = GetIntArg(args, "--port") ?? 5280;
            using var server = new DevServer(port);
            using var cts = new CancellationTokenSource();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            server.RunAsync(cts.Token).GetAwaiter().GetResult();
        }
        else
        {
            var devUrl = GetStringArg(args, "--dev-url");
            using var host = new AppHost(devUrl);
            host.Run();

            // Best-effort cleanup with a hard timeout — don't let
            // hung runspaces / SSH connections keep the process alive.
            var cleanupDone = new ManualResetEventSlim();
            var cleanupThread = new Thread(() =>
            {
                try { host.Dispose(); } catch { /* best-effort */ }
                cleanupDone.Set();
            }) { IsBackground = true };
            cleanupThread.Start();

            if (!cleanupDone.Wait(TimeSpan.FromSeconds(3)))
            {
                DiagnosticLog.Log("Shutdown cleanup timed out after 3s — force exiting");
            }
            Environment.Exit(0);
        }
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Contains(flag);
    }

    private static string? GetStringArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static int? GetIntArg(string[] args, string name)
    {
        var value = GetStringArg(args, name);
        return value != null && int.TryParse(value, out var result) ? result : null;
    }
}
