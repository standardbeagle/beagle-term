using BeagleTerm.PowerShell;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Shared wiring for forwarding a session's job lifecycle events
/// (job.discovered / job.stateChanged / job.removed / job.outputAvailable) to whoever is attached.
///
/// Extracted from PsRpcHandler and SmRpcHandler, which carried byte-identical copies after
/// the Start-Job bridge fix. Centralizing the payload shape keeps ps.execute and sm.exec
/// job notifications consistent and prevents copy/paste drift.
///
/// <para>
/// Events go out through <see cref="SessionManagerInstance.SendNotificationAsync"/>, the manager's
/// own rebinding path, never to a captured client. The wiring used to close over the
/// <c>ServerClient</c> that issued the first exec: a job outlives the connection that started it
/// (that is the point of a job), so after any reconnect its events were written to a dead socket
/// for the rest of the manager's life.
/// </para>
/// <para>
/// Called once, by the manager's constructor, with the tracker its Dispose runs — so there is
/// exactly one subscription per manager and it is removed with it.
/// </para>
/// </summary>
internal static class JobNotificationWiring
{
    public static void Wire(SessionManagerInstance sm, EventSubscriptionTracker subscriptions)
    {
        var sessionId = sm.Id;
        var jobs = sm.JobManager;

        Action<BeagleJob> onCreated = job =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.discovered", new
            {
                sessionId,
                id = job.Id,
                instanceId = job.InstanceId.ToString(),
                name = job.Name,
                state = job.State.ToString(),
                hasMoreData = job.HasMoreData,
                command = Secrets.SecretText.RedactOrNull(job.Command),
                startTime = job.StartTime,
                endTime = job.EndTime
            });
            _ = sm.SendNotificationAsync(notification);
        };
        subscriptions.Track(() => jobs.JobCreated += onCreated, () => jobs.JobCreated -= onCreated);

        Action<BeagleJob> onStateChanged = job =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.stateChanged", new
            {
                sessionId,
                instanceId = job.InstanceId.ToString(),
                state = job.State.ToString(),
                hasMoreData = job.HasMoreData,
                endTime = job.EndTime
            });
            _ = sm.SendNotificationAsync(notification);
        };
        subscriptions.Track(() => jobs.JobStateChanged += onStateChanged, () => jobs.JobStateChanged -= onStateChanged);

        Action<Guid> onRemoved = instanceId =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.removed", new
            {
                sessionId,
                instanceId = instanceId.ToString()
            });
            _ = sm.SendNotificationAsync(notification);
        };
        subscriptions.Track(() => jobs.JobRemoved += onRemoved, () => jobs.JobRemoved -= onRemoved);

        Action<int, Guid> onOutputAvailable = (jobId, instanceId) =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.outputAvailable", new
            {
                sessionId,
                id = jobId,
                instanceId = instanceId.ToString()
            });
            _ = sm.SendNotificationAsync(notification);
        };
        subscriptions.Track(() => jobs.JobOutputAvailable += onOutputAvailable, () => jobs.JobOutputAvailable -= onOutputAvailable);
    }

    /// <summary>
    /// The same four notifications for a session whose jobs run in its runspace host
    /// (docs/design/live-upgrade.md §11.3 <c>job</c> events), with the same payloads — the command
    /// redacted here, where the secrets are.
    /// </summary>
    public static void WireHosted(SessionManagerInstance sm, RunspaceHost.HostedRunspace hosted, EventSubscriptionTracker subscriptions)
    {
        var sessionId = sm.Id;
        Action<string, RunspaceHost.JobSnapshot> onJob = (what, job) =>
        {
            var instanceId = job.InstanceId.ToString();
            string? notification = what switch
            {
                "created" => JsonRpcProtocol.SerializeNotification("job.discovered", new
                {
                    sessionId,
                    id = job.Id,
                    instanceId,
                    name = job.Name,
                    state = job.State,
                    hasMoreData = job.HasMoreData,
                    command = Secrets.SecretText.RedactOrNull(job.Command),
                    startTime = job.StartTime,
                    endTime = job.EndTime
                }),
                "stateChanged" => JsonRpcProtocol.SerializeNotification("job.stateChanged", new
                {
                    sessionId,
                    instanceId,
                    state = job.State,
                    hasMoreData = job.HasMoreData,
                    endTime = job.EndTime
                }),
                "removed" => JsonRpcProtocol.SerializeNotification("job.removed", new { sessionId, instanceId }),
                "outputAvailable" => JsonRpcProtocol.SerializeNotification("job.outputAvailable", new
                {
                    sessionId,
                    id = job.Id,
                    instanceId
                }),
                _ => null,
            };
            if (notification is not null) _ = sm.SendNotificationAsync(notification);
        };
        subscriptions.Track(() => hosted.JobEvent += onJob, () => hosted.JobEvent -= onJob);
    }
}
