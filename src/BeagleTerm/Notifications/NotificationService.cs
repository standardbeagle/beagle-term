using BeagleTerm.Utilities;
using System.Collections.Concurrent;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.Notifications;

/// <summary>
/// Central notification service that subscribes to output events from managers,
/// feeds lines into the watch rule engine, and emits notifications.
/// </summary>
public sealed class NotificationService : IDisposable
{
    private readonly WatchRuleEngine _watchRuleEngine;
    private readonly ConcurrentQueue<Notification> _recentNotifications = new();
    private const int MaxRecentNotifications = 100;
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));
    private bool _disposed;

    /// <summary>
    /// Fired when a new notification is produced (from watch rules or system events).
    /// </summary>
    public event Action<Notification>? NotificationEmitted;

    public WatchRuleEngine WatchRuleEngine => _watchRuleEngine;

    public NotificationService(
        BackgroundProcessManager backgroundManager,
        Pty.PtySessionManager ptySessionManager,
        BeagleJobManager jobManager)
    {
        _watchRuleEngine = new WatchRuleEngine();
        BuiltInWatchRules.Register(_watchRuleEngine);

        // Forward watch rule notifications
        _tracker.Track(
            () => _watchRuleEngine.NotificationProduced += OnNotificationProduced,
            () => _watchRuleEngine.NotificationProduced -= OnNotificationProduced);

        // Subscribe to background process output
        Action<string, TerminalOutput> onOutputReceived = (processId, output) =>
        {
            if (output is TextOutput text)
            {
                var proc = backgroundManager.Get(processId);
                var command = proc?.Command;
                _watchRuleEngine.ProcessLine(processId, NotificationSource.BackgroundProcess, command, text.Block.Content);
            }
            else if (output is ErrorOutput error)
            {
                _watchRuleEngine.ProcessLine(processId, NotificationSource.BackgroundProcess, null, error.Message);
            }
        };
        _tracker.Track(
            () => backgroundManager.OutputReceived += onOutputReceived,
            () => backgroundManager.OutputReceived -= onOutputReceived);

        // Background process completion notification
        Action<BackgroundProcess> onProcessCompleted = proc =>
        {
            var severity = proc.WasCancelled ? NotificationSeverity.Warning
                         : proc.ExitCode == 0 ? NotificationSeverity.Success
                         : NotificationSeverity.Error;
            var title = proc.WasCancelled ? "Process Cancelled"
                      : proc.ExitCode == 0 ? "Process Completed"
                      : "Process Failed";
            var message = $"`{TruncateCommand(proc.Command)}` exited with code {proc.ExitCode}";

            EmitNotification(new Notification
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                SourceId = proc.Id,
                Source = NotificationSource.BackgroundProcess,
                Severity = severity,
                Title = title,
                Message = message,
                AutoDismissAfter = severity == NotificationSeverity.Success ? TimeSpan.FromSeconds(5) : null
            });
        };
        _tracker.Track(
            () => backgroundManager.ProcessCompleted += onProcessCompleted,
            () => backgroundManager.ProcessCompleted -= onProcessCompleted);

        // Subscribe to PTY rich output (stripped ANSI text)
        EventHandler<Pty.PtyRichOutputEventArgs> onRichOutputReceived = (_, e) =>
        {
            // Process each line individually
            foreach (var line in e.Data.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                _watchRuleEngine.ProcessLine(e.SessionId, NotificationSource.PtySession, null, line.Trim());
            }
        };
        _tracker.Track(
            () => ptySessionManager.RichOutputReceived += onRichOutputReceived,
            () => ptySessionManager.RichOutputReceived -= onRichOutputReceived);

        // PTY session exit notification
        EventHandler<Pty.PtyExitEventArgs> onSessionExited = (_, e) =>
        {
            var severity = e.ExitCode == 0 ? NotificationSeverity.Info : NotificationSeverity.Warning;
            var title = e.ExitCode == 0 ? "PTY Session Exited"
                      : e.ExitCode == null ? "PTY Session Exited"
                      : "PTY Session Failed";
            var message = e.ExitCode.HasValue
                ? $"PTY session exited with code {e.ExitCode.Value}"
                : "PTY session exited (exit code unknown)";
            EmitNotification(new Notification
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                SourceId = e.SessionId,
                Source = NotificationSource.PtySession,
                Severity = severity,
                Title = title,
                Message = message,
                AutoDismissAfter = severity == NotificationSeverity.Info ? TimeSpan.FromSeconds(5) : null
            });
        };
        _tracker.Track(
            () => ptySessionManager.SessionExited += onSessionExited,
            () => ptySessionManager.SessionExited -= onSessionExited);

        // Subscribe to PowerShell job state changes
        Action<BeagleJob> onJobStateChanged = job =>
        {
            if (job.State == BeagleJobState.Failed)
            {
                EmitNotification(new Notification
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    SourceId = job.InstanceId.ToString(),
                    Source = NotificationSource.PowerShellJob,
                    Severity = NotificationSeverity.Error,
                    Title = "Job Failed",
                    Message = $"Job '{job.Name}' failed"
                });
            }
            else if (job.State == BeagleJobState.Completed)
            {
                EmitNotification(new Notification
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    SourceId = job.InstanceId.ToString(),
                    Source = NotificationSource.PowerShellJob,
                    Severity = NotificationSeverity.Success,
                    Title = "Job Completed",
                    Message = $"Job '{job.Name}' completed",
                    AutoDismissAfter = TimeSpan.FromSeconds(5)
                });
            }
        };
        _tracker.Track(
            () => jobManager.JobStateChanged += onJobStateChanged,
            () => jobManager.JobStateChanged -= onJobStateChanged);
    }

    public IReadOnlyList<Notification> GetRecentNotifications()
    {
        return _recentNotifications.ToArray();
    }

    /// <summary>
    /// Clear all buffered notifications. Used during test reset to prevent
    /// stale notifications from prior test runs leaking into subsequent tests.
    /// </summary>
    public void ClearRecentNotifications()
    {
        _recentNotifications.Clear();
    }

    /// <summary>Something the app itself has to say, to every page.</summary>
    public void Announce(Notification notification) => EmitNotification(notification);

    private readonly ConcurrentQueue<(Notification What, Action Told)> _forFirstPage = new();

    /// <summary>Something found before any page was there: the first page that asks gets it as news, not as an entry already read.</summary>
    public void TellFirstPage(Notification notification, Action told) => _forFirstPage.Enqueue((notification, told));

    internal bool TryTakeForFirstPage(out (Notification What, Action Told) news) => _forFirstPage.TryDequeue(out news);

    private void OnNotificationProduced(Notification notification)
    {
        EmitNotification(notification);
    }

    private void EmitNotification(Notification notification)
    {
        // Add to capped queue
        _recentNotifications.Enqueue(notification);
        while (_recentNotifications.Count > MaxRecentNotifications)
            _recentNotifications.TryDequeue(out _);

        NotificationEmitted?.Invoke(notification);
    }

    private static string TruncateCommand(string command, int maxLength = 50)
    {
        return command.Length <= maxLength ? command : command[..(maxLength - 3)] + "...";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tracker.Dispose();
    }
}
