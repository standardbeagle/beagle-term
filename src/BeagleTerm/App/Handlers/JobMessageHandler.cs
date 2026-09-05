using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

internal sealed class JobMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;

    public JobMessageHandler(MessageSender sender, SessionManager sessionManager)
    {
        _sender = sender;
        _sessionManager = sessionManager;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("listJobs", _ => { HandleListJobs(); return Task.CompletedTask; });
        register("getJobOutput", p => { HandleGetJobOutput(p); return Task.CompletedTask; });
        register("stopJob", p => { HandleStopJob(p); return Task.CompletedTask; });
        register("removeJob", p => { HandleRemoveJob(p); return Task.CompletedTask; });
    }

    private void HandleListJobs()
    {
        var jobManager = _sessionManager.JobManager;
        var jobs = jobManager.GetJobs().Select(job => new
        {
            id = job.Id,
            instanceId = job.InstanceId.ToString(),
            name = job.Name,
            state = job.State.ToString(),
            hasMoreData = job.HasMoreData,
            command = job.Command,
            startTime = job.StartTime,
            endTime = job.EndTime
        });

        _sender.Send("job:list", new { jobs });
    }

    private void HandleGetJobOutput(JsonElement payload)
    {
        var jobManager = _sessionManager.JobManager;

        int? jobId = null;
        if (payload.TryGetProperty("id", out var idElement))
        {
            jobId = idElement.GetInt32();
        }
        else if (payload.TryGetProperty("instanceId", out var instanceIdElement))
        {
            var instanceId = instanceIdElement.GetString()!;
            if (Guid.TryParse(instanceId, out var guid))
            {
                var job = jobManager.GetJobByInstanceId(guid);
                jobId = job?.Id;
            }
        }

        if (jobId == null)
        {
            _sender.ReplyError("getJobOutput", RequestIds.From(payload), "Job not found");
            return;
        }

        var keep = payload.TryGetProperty("keep", out var keepElement) && keepElement.GetBoolean();
        var output = jobManager.ReceiveJob(jobId.Value, keep);

        if (output != null)
        {
            var job = jobManager.GetJob(jobId.Value);
            _sender.Send("job:output", new
            {
                instanceId = job?.InstanceId.ToString() ?? "",
                output = output.Output,
                errors = output.Errors,
                warnings = output.Warnings,
                hasMoreData = output.HasMoreData,
                // Non-zero => this is the retained head, not the whole job output.
                droppedCount = output.DroppedCount
            });
        }
        else
        {
            _sender.ReplyError("getJobOutput", RequestIds.From(payload), $"Failed to get output for job: {jobId}");
        }
    }

    private void HandleStopJob(JsonElement payload)
    {
        var jobManager = _sessionManager.JobManager;

        int? jobId = null;
        if (payload.TryGetProperty("id", out var idElement))
        {
            jobId = idElement.GetInt32();
        }
        else if (payload.TryGetProperty("instanceId", out var instanceIdElement))
        {
            var instanceId = instanceIdElement.GetString()!;
            if (Guid.TryParse(instanceId, out var guid))
            {
                var job = jobManager.GetJobByInstanceId(guid);
                jobId = job?.Id;
            }
        }

        if (jobId == null)
        {
            _sender.ReplyError("stopJob", RequestIds.From(payload), "Job not found");
            return;
        }

        var success = jobManager.StopJob(jobId.Value);
        var job2 = jobManager.GetJob(jobId.Value);
        _sender.Send("job:stopped", new { instanceId = job2?.InstanceId.ToString() ?? "", success });
    }

    private void HandleRemoveJob(JsonElement payload)
    {
        var jobManager = _sessionManager.JobManager;

        int? jobId = null;
        if (payload.TryGetProperty("id", out var idElement))
        {
            jobId = idElement.GetInt32();
        }
        else if (payload.TryGetProperty("instanceId", out var instanceIdElement))
        {
            var instanceId = instanceIdElement.GetString()!;
            if (Guid.TryParse(instanceId, out var guid))
            {
                var job = jobManager.GetJobByInstanceId(guid);
                jobId = job?.Id;
            }
        }

        if (jobId == null)
        {
            _sender.ReplyError("removeJob", RequestIds.From(payload), "Job not found");
            return;
        }

        var force = payload.TryGetProperty("force", out var forceElement) && forceElement.GetBoolean();
        var job2 = jobManager.GetJob(jobId.Value);
        var instanceIdStr = job2?.InstanceId.ToString() ?? "";
        var success = jobManager.RemoveJob(jobId.Value, force);

        _sender.Send("job:removed", new { instanceId = instanceIdStr, success });
    }
}
