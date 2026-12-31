using System.Net;
using BeagleTerm.App;
using BeagleTerm.App.Crash;

namespace BeagleTerm;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack's install / update / uninstall hooks. Runs first and exits the process for those
        // invocations; for a normal launch (or a dev build) it returns at once.
        // Before an uninstall, the web host's start-at-log-in entries go too: they name an exe that is
        // about to be deleted (bctl web start --at-login; WebAutostart). Then every instance's session
        // server is stopped and the server images removed, keeping user data (UninstallCleanup).
        // A downloaded update goes in when the user says so (UpdateService.Apply), never by itself at the next start.
        Velopack.VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ =>
            {
                try { App.RemoteAccess.WebAutostart.RemoveAll(); }
                catch (Exception ex) { DiagnosticLog.Log($"[Uninstall] removing the web host's log-in entries failed: {ex.Message}"); }
                new App.SignInStart().Remove();
                App.UninstallCleanup.OnBeforeUninstall();
            })
            .Run();

        BeagleTerm.Utilities.WallClock.Note();

        // FIRST, before Photino, the WebView, or any message pump: take this process's console and
        // hide it. Creating a local PTY allocates one in-process, and in a shell-launched GUI that
        // allocation produces a briefly visible console window. See HiddenConsole.
        if (OperatingSystem.IsWindows())
            HiddenConsole.ClaimHidden();

        // Out of the install directory before anything is started: the daemon, shells, tman, ssh and the WebView all
        // inherit this process's working directory, and one inside the install pins it against the next install.
        BeagleTerm.Utilities.LaunchDirectory.LeaveInstallDirectory();

        // Several handlers used to wait synchronously on a bridge (ResolvePty, GetHistory,
        // GetEnvironmentInfo — sync-over-async), and during a reconnect each parked a pool thread
        // for the whole window. With the default minimum (one per core) the pool then grew a thread
        // only every ~0.5s, so the read loop, every request's heartbeat and the continuations that
        // would have released those threads all queued behind them: the first command after a
        // reconnect timed out with "no reply and no progress". Those calls are async now
        // (ISessionContext.*Async); the floor stays as a margin for whatever blocking work remains
        // on the pool, so a burst of it cannot reintroduce the same stall.
        ThreadPool.GetMinThreads(out var minWorkers, out var minIo);
        ThreadPool.SetMinThreads(Math.Max(minWorkers, 32), minIo);

        // The try/catch below sees only what Run() throws synchronously. The common WinExe crash
        // is on another thread — a Photino callback, a thread-pool continuation, a faulted task
        // nobody awaited — and those used to end the process with no dialog and no crash.log.
        // Same dialog, same log, for every route out.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ReportCrash(e.ExceptionObject as Exception ?? new Exception($"Unhandled: {e.ExceptionObject}"),
                exitProcess: false); // the runtime terminates after this handler returns
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // Recorded, never shown: since .NET 4.5 an unobserved task exception does not end the
            // process, so a crash dialog for one tells the user the app died while it carries on.
            // It used to show one — and, sharing the once-only flag, suppress the dialog for a
            // real crash that came after. The report is still written for diagnosis.
            DiagnosticLog.Log($"Unobserved task exception: {e.Exception}");
            new CrashReport
            {
                Exception = e.Exception,
                Explanation = new CrashExplanation("Unobserved background task failure (not fatal)",
                    "A background task failed and nothing awaited it. The app kept running."),
                Running = CrashPhase.IsRunning,
                DiagnosticLogPath = DiagnosticLog.CurrentPath,
            }.Write();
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
    /// The root of every route out of the app: writes the crash report and shows the crash dialog,
    /// once. Re-entrant and idempotent — the unhandled-exception hook and the Run() catch can both
    /// fire for the same failure, and a second dialog on top of the first helps nobody. Never
    /// throws: if any step fails the next still runs.
    /// </summary>
    private static void ReportCrash(Exception ex, bool exitProcess)
    {
        if (Interlocked.Exchange(ref _crashReported, 1) != 0)
        {
            if (exitProcess) Environment.Exit(1);
            return;
        }

        var running = CrashPhase.IsRunning;
        CrashExplanation explanation;
        try { explanation = CrashExplainer.Explain(ex, running); }
        catch { explanation = new CrashExplanation("BeagleTerm couldn't start", "Something went wrong."); }

        try { DiagnosticLog.Log($"FATAL ({(running ? "running" : "startup")}): {ex}"); DiagnosticLog.FlushNow(); }
        catch { /* the report below carries the exception regardless */ }

        var report = new CrashReport
        {
            Exception = ex,
            Explanation = explanation,
            Running = running,
            DiagnosticLogPath = SafeLogPath(),
        };
        var reportPath = report.Write();
        // Counted only if the user agreed to usage statistics (and the service exists): the type and our
        // own frames, never the message (docs/privacy/telemetry.md).
        try { BeagleTerm.App.Telemetry.AppTelemetry.RecordCrash(ex); } catch { /* never in the crash path's way */ }

        var choice = CrashDialog.Show(explanation, ex, SafeRender(report), reportPath, running);
        if (choice == CrashDialog.Choice.TryAgain) CrashDialog.Relaunch();

        if (exitProcess) Environment.Exit(1);
    }

    private static string? SafeLogPath()
    {
        try { return DiagnosticLog.CurrentPath; } catch { return null; }
    }

    private static string SafeRender(CrashReport report)
    {
        try { return report.Render(); } catch { return report.Exception.ToString(); }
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

        // Core's failure notes (CoreLog) go to this process's log; they were Debug.WriteLine, gone in Release.
        BeagleTerm.Core.Utilities.CoreLog.Sink = (category, message) => DiagnosticLog.Log($"[{category}] {message}");

        // What the SDK writes to syslog, decided before the SDK reads its config (PowerShellLogging says the rule).
        DiagnosticLog.Log($"[PowerShellLogging] {BeagleTerm.Core.PowerShell.PowerShellLogging.ApplyForThisProcess()}");

        // `--crash-test <kind>`: raises the failure the crash dialog explains, so the dialog can be
        // seen and checked without breaking an install. Not documented to users; harmless if found.
        if (GetStringArg(args, "--crash-test") is { } crashTest)
            throw CrashTest(crashTest);

        if (HasFlag(args, "--serve"))
        {
            // The optional web host add-on (src/BeagleTerm.Web, beagle-web), run in the foreground. It is its
            // own executable because it alone needs ASP.NET Core; a missing add-on or runtime is reported here.
            Environment.ExitCode = App.WebHostLauncher.Run(args);
            return;
        }

        if (HasFlag(args, "--dev-server"))
        {
            var port = GetIntArg(args, "--port") ?? 5280;
            using var cts = new CancellationTokenSource();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            ServeAsync(port, cts.Token).GetAwaiter().GetResult();
        }
        else
        {
            // `--exit` / `--close-all` (the Jump List tasks) talk to a running GUI; they never start one.
            if (OperatingSystem.IsWindows() && AppControl.TryRunCommandLine(args))
                return;

            // Before anything a window needs. Held until the process ends.
            using var start = OperatingSystem.IsWindows() ? WindowStart.Enter(WindowStart.By(args)) : null;
            if (OperatingSystem.IsWindows() && start is null)
                return;

            if (OperatingSystem.IsWindows())
                WindowsShell.SetProcessAppId();

            var devUrl = GetStringArg(args, "--dev-url");
            var openArg = GetStringArg(args, "--open");
            var openUri = LaunchUrl.ValidOpenUri(openArg);
            if (openArg != null && openUri == null)
                DiagnosticLog.Log($"--open ignored: not a wsl://, ssh:// or workspace:// host ({openArg})");
            using var host = new AppHost(devUrl, openUri, onFatal: ex => ReportCrash(ex, exitProcess: true));
            WindowsRestart.Register(devUrl);
            host.Run();

            // Best-effort cleanup with a hard timeout — don't let
            // hung runspaces / SSH connections keep the process alive.
            var cleanupWatch = System.Diagnostics.Stopwatch.StartNew();
            var cleanupDone = new ManualResetEventSlim();
            var cleanupThread = new Thread(() =>
            {
                try { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best-effort */ }
                cleanupDone.Set();
            }) { IsBackground = true };
            cleanupThread.Start();

            if (!cleanupDone.Wait(TimeSpan.FromSeconds(3)))
            {
                DiagnosticLog.Log("Shutdown cleanup timed out after 3s — force exiting");
            }
            else
            {
                DiagnosticLog.Log($"Shutdown complete: cleanup finished in {cleanupWatch.ElapsedMilliseconds}ms");
            }

            // "Close all": only now, with the router gone, so nothing respawns the daemon.
            if (host.CloseAllRequested)
                AppControl.StopLocalDaemon("close all");
            Environment.Exit(0);
        }
    }

    private static async Task ServeAsync(int port, CancellationToken ct)
    {
        await using var server = new DevServer(port);
        // A dev server has no window to wait for: from here it is serving, and a failure is
        // "stopped", not "could not start".
        CrashPhase.MarkRunning();
        try
        {
            await server.RunAsync(ct);
        }
        catch (HttpListenerException ex) when (port != 0)
        {
            // Not a crash: the port was asked for by name, and something else has it.
            Console.Error.WriteLine(await DevServer.CannotListenAsync(port, ex));
            Environment.ExitCode = 1;
        }
    }

    private static Exception CrashTest(string kind)
    {
        switch (kind)
        {
            case "running":
                CrashPhase.MarkRunning();
                return new InvalidOperationException("Simulated failure while running (--crash-test running).");
            case "no-page":
                return new ArgumentException(
                    "Startup Parameters Are Not Valid: \nAn initial URL or HTML string must be supplied in StartUrl or StartString.");
            case "webview2":
                return new DllNotFoundException("Unable to load DLL 'WebView2Loader.dll' or one of its dependencies.");
            case "webview-start":
                return new BeagleTerm.App.WebViewDidNotStartException(@"C:\Users\you\AppData\Local\Photino", TimeSpan.FromSeconds(60));
            case "missing":
                return new FileNotFoundException("Could not load file or assembly.", "BeagleTerm.Services, Version=1.0.0.0");
            case "schema":
                return new BeagleTerm.Store.SessionStoreSchemaTooNewException(storedVersion: 12, supportedVersion: 11);
            default:
                return new InvalidOperationException($"Simulated startup failure (--crash-test {kind}).");
        }
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Contains(flag);
    }

    private static string? GetStringArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == name && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.Ordinal))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }

    private static int? GetIntArg(string[] args, string name)
    {
        var value = GetStringArg(args, name);
        return value != null && int.TryParse(value, out var result) ? result : null;
    }
}
