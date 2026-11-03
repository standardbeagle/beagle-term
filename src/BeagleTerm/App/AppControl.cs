using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// How something OUTSIDE the window — the tray menu, the Start Menu / taskbar Jump List, a second
/// `BeagleTerm.exe --exit` — asks the running GUI to leave.
/// <para>
/// Two acts, deliberately separate (the tmux model): <see cref="AppCommand.Exit"/> closes the GUI
/// and leaves every session running in the daemon; <see cref="AppCommand.CloseAll"/> also stops
/// the local daemon, and with it every local session.
/// </para>
/// Named events rather than a pipe: they are scoped per instance and need no listener protocol, and a
/// second process only has to open one and set it.
/// </summary>
public enum AppCommand { Exit, CloseAll }

public static class AppControl
{
    private static string EventName(AppCommand command) =>
        $"Local\\BeagleTerm.{BeagleTermPaths.InstanceName}.{command}";

    /// <summary>Asks a running GUI of this instance to act. False when none is running.</summary>
    public static bool Signal(AppCommand command)
    {
        if (!EventWaitHandle.TryOpenExisting(EventName(command), out var handle)) return false;
        using (handle) return handle.Set();
    }

    /// <summary>
    /// Handles `--exit` / `--close-all` on the command line. Returns true when the arguments were a
    /// control command, i.e. this process must not start a GUI of its own.
    /// </summary>
    public static bool TryRunCommandLine(string[] args)
    {
        var command = args.Contains("--close-all") ? AppCommand.CloseAll
            : args.Contains("--exit") ? AppCommand.Exit
            : (AppCommand?)null;
        if (command is null) return false;

        if (Signal(command.Value)) return true;

        // No GUI is running. `Exit` has nothing to do; `Close all` still has a daemon to stop.
        if (command == AppCommand.CloseAll)
            StopLocalDaemon("close all (no GUI running)");
        return true;
    }

    public static void StopLocalDaemon(string reason)
    {
        try
        {
            LocalServerDiscovery.StopAll(allInstances: false, reason: reason,
                log: m => DiagnosticLog.Log($"[AppControl] {m}"));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[AppControl] stopping the local daemon failed: {ex.Message}");
        }
    }

    /// <summary>Listens for the control events until disposed.</summary>
    public sealed class Listener : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<EventWaitHandle> _handles = [];

        public Listener(Action<AppCommand> onCommand)
        {
            foreach (var command in Enum.GetValues<AppCommand>())
            {
                var handle = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(command));
                _handles.Add(handle);
                var captured = command;
                new Thread(() =>
                {
                    try
                    {
                        var wait = new[] { handle, _cts.Token.WaitHandle };
                        while (WaitHandle.WaitAny(wait) == 0)
                        {
                            try { onCommand(captured); }
                            catch (Exception ex) { DiagnosticLog.Log($"[AppControl] {captured} failed: {ex.Message}"); }
                        }
                    }
                    catch (ObjectDisposedException) { /* disposed while waiting: the listener is gone */ }
                }) { IsBackground = true, Name = $"app-control-{command}" }.Start();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            foreach (var h in _handles) h.Dispose();
        }
    }
}
