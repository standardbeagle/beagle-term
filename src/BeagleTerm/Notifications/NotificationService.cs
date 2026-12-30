using BeagleTerm.Utilities;
using System.Collections.Concurrent;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.Notifications;

/// <summary>
/// What the window tells the user: finished and failed PowerShell jobs, and what the app itself has to say.
/// </summary>
public sealed class NotificationService : IDisposable
{
    private readonly ConcurrentQueue<Notification> _recentNotifications = new();
    private const int MaxRecentNotifications = 100;
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));
    private bool _disposed;

    /// <summary>
    /// Fired when a new notification is produced.
    /// </summary>
    public event Action<Notification>? NotificationEmitted;

    public NotificationService(BeagleJobManager jobManager)
    {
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

    private void EmitNotification(Notification notification)
    {
        // Add to capped queue
        _recentNotifications.Enqueue(notification);
        while (_recentNotifications.Count > MaxRecentNotifications)
            _recentNotifications.TryDequeue(out _);

        NotificationEmitted?.Invoke(notification);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tracker.Dispose();
    }
}
