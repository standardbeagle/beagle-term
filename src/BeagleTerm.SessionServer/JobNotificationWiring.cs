using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Shared wiring for forwarding a session's job lifecycle events
/// (job.discovered / job.stateChanged / job.removed / job.outputAvailable) to a client.
///
/// Extracted from PsRpcHandler and SmRpcHandler, which carried byte-identical copies after
/// the Start-Job bridge fix. Centralizing the payload shape keeps ps.execute and sm.exec
/// job notifications consistent and prevents copy/paste drift.
///
/// Caller owns the once-per-session dedup guard (its own wired-set) and invokes Wire only
/// on the winning add, so the JobManager is subscribed exactly once per session.
/// </summary>
internal static class JobNotificationWiring
{
    public static void Wire(string sessionId, SessionManagerInstance sm, ServerClient client)
    {
        sm.JobManager.JobCreated += (job) =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.discovered", new
            {
                sessionId,
                id = job.Id,
                instanceId = job.InstanceId.ToString(),
                name = job.Name,
                state = job.State.ToString(),
                hasMoreData = job.HasMoreData,
                command = job.Command,
                startTime = job.StartTime,
                endTime = job.EndTime
            });
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        };

        sm.JobManager.JobStateChanged += (job) =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.stateChanged", new
            {
                sessionId,
                instanceId = job.InstanceId.ToString(),
                state = job.State.ToString(),
                hasMoreData = job.HasMoreData,
                endTime = job.EndTime
            });
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        };

        sm.JobManager.JobRemoved += (instanceId) =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.removed", new
            {
                sessionId,
                instanceId = instanceId.ToString()
            });
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        };

        sm.JobManager.JobOutputAvailable += (jobId, instanceId) =>
        {
            var notification = JsonRpcProtocol.SerializeNotification("job.outputAvailable", new
            {
                sessionId,
                id = jobId,
                instanceId = instanceId.ToString()
            });
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        };
    }
}
