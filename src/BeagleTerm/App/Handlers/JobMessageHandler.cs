using System.Text.Json;
using BeagleTerm.App.Capabilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Background-job controls (<c>listJobs</c>, <c>getJobOutput</c>, <c>stopJob</c>, <c>job:markSeen</c>, <c>removeJob</c>).
///
/// <para>
/// Jobs belong to a session manager, and the managers the user types into live in the session
/// server — that is where <c>Start-Job</c> runs and where <c>job:discovered</c> comes from. These
/// handlers used to act on the GUI process's own <c>JobManager</c>, a different object that never
/// held those jobs: a job the daemon announced showed in the sidebar and could not be read,
/// stopped or removed, and a list reload came back without it. Every request here now names its
/// session manager (<c>sessionManagerId</c>) and is forwarded to THAT manager's host
/// (<see cref="SessionRuntimeProxy"/>); the frontend stamps each job with the manager that
/// announced it. A request with no manager id addresses the default one, except <c>listJobs</c>,
/// which with no id lists every connected manager (one <c>job:list</c> per manager).
/// </para>
/// </summary>
internal sealed class JobMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManagerBridgeResolver _resolver;

    public JobMessageHandler(MessageSender sender, SessionManagerBridgeResolver resolver)
    {
        _sender = sender;
        _resolver = resolver;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("listJobs", HandleListJobsAsync);
        register("getJobOutput", HandleGetJobOutputAsync);
        register("stopJob", HandleStopJobAsync);
        register("job:markSeen", HandleMarkSeenAsync);
        register("removeJob", HandleRemoveJobAsync);
    }

    private async Task HandleListJobsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (ids.RoutingSessionId is { } named)
        {
            var error = await ListOneAsync(named);
            if (error is not null) _sender.ReplyError("listJobs", ids, error);
            return;
        }

        // No manager named: every connected manager's jobs, each list tagged with its owner so
        // the frontend replaces one manager's jobs without touching another's. A manager that
        // cannot answer is skipped — one unreachable host must not blank the others.
        var managers = _resolver.AllManagerIds();
        var errors = await Task.WhenAll(managers.Select(ListOneAsync));
        for (var i = 0; i < managers.Count; i++)
        {
            if (errors[i] is { } err)
                DiagnosticLog.Log($"[JobMessageHandler] listJobs skipped {managers[i]}: {err}");
        }
    }

    /// <summary>Lists one manager's jobs onto <c>job:list</c>. Returns an error message, or null on success.</summary>
    private async Task<string?> ListOneAsync(string sessionManagerId)
    {
        try
        {
            var proxy = await _resolver.GetProxyAsync(sessionManagerId);
            var result = await proxy.ListJobsAsync();
            if (result.Value is not { } value) return result.Error ?? "Failed to list jobs";

            var jobs = value.TryGetProperty("jobs", out var jobsEl) && jobsEl.ValueKind == JsonValueKind.Array
                ? JsonSerializer.Deserialize<List<Dictionary<string, object?>>>(jobsEl.GetRawText()) ?? []
                : [];
            foreach (var job in jobs) job["sessionManagerId"] = sessionManagerId;

            _sender.Send("job:list", new { sessionManagerId, jobs });
            return null;
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            return ErrorSanitizer.ForClient(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[JobMessageHandler] listJobs failed for {sessionManagerId}: {ex}");
            return ErrorSanitizer.ForClient(ex);
        }
    }

    private async Task HandleGetJobOutputAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var keep = payload.TryGetProperty("keep", out var keepEl) && keepEl.ValueKind == JsonValueKind.True;
        JsonElement? after = payload.TryGetProperty("after", out var afterEl) && afterEl.ValueKind == JsonValueKind.Object
            ? afterEl.Clone() : null;

        await WithJobAsync("getJobOutput", payload, ids, async (proxy, instanceId) =>
        {
            var result = await proxy.GetJobOutputAsync(instanceId, keep, after);
            if (result.Value is not { } value)
            {
                _sender.ReplyError("getJobOutput", ids, result.Error ?? $"Failed to get output for job: {instanceId}");
                return;
            }

            var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(value.GetRawText()) ?? [];
            fields["sessionManagerId"] = proxy.SessionManagerId;
            fields.TryAdd("instanceId", instanceId);
            // Echoes the request's ids: the reader matches its own answer instead of every open
            // list consuming every job's output, and a failure settles the same request.
            _sender.ReplyAs("job:output", ids, fields);
        });
    }

    private async Task HandleStopJobAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        await WithJobAsync("stopJob", payload, ids, async (proxy, instanceId) =>
        {
            var result = await proxy.StopJobAsync(instanceId);
            if (result.Value is not { } value)
            {
                _sender.ReplyError("stopJob", ids, result.Error ?? "Failed to stop job");
                return;
            }

            _sender.Send("job:stopped", new
            {
                sessionManagerId = proxy.SessionManagerId,
                instanceId,
                success = value.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True
            });
        });
    }

    /// <summary>Answered by the daemon's own <c>job:seen</c>, which every window hears.</summary>
    private async Task HandleMarkSeenAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        await WithJobAsync("job:markSeen", payload, ids, async (proxy, instanceId) =>
        {
            var result = await proxy.MarkJobSeenAsync(instanceId);
            if (result.Value is null) _sender.ReplyError("job:markSeen", ids, result.Error ?? "Failed to mark job seen");
        });
    }

    private async Task HandleRemoveJobAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var force = payload.TryGetProperty("force", out var forceEl) && forceEl.ValueKind == JsonValueKind.True;

        await WithJobAsync("removeJob", payload, ids, async (proxy, instanceId) =>
        {
            var result = await proxy.RemoveJobAsync(instanceId, force);
            if (result.Value is not { } value)
            {
                _sender.ReplyError("removeJob", ids, result.Error ?? "Failed to remove job");
                return;
            }

            _sender.Send("job:removed", new
            {
                sessionManagerId = proxy.SessionManagerId,
                instanceId,
                success = value.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True
            });
        });
    }

    /// <summary>
    /// Resolves the job's owning manager and runs <paramref name="action"/> against it, answering
    /// every failure on <c>{method}:error</c> with the request's ids rather than dropping it.
    /// </summary>
    private async Task WithJobAsync(string method, JsonElement payload, RequestIds ids,
        Func<SessionRuntimeProxy, string, Task> action)
    {
        var instanceId = payload.TryGetProperty("instanceId", out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() : null;
        if (!Guid.TryParse(instanceId, out _))
        {
            _sender.ReplyError(method, ids, "Job not found");
            return;
        }

        try
        {
            var proxy = await _resolver.GetProxyAsync(_resolver.Resolve(ids));
            await action(proxy, instanceId!);
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            _sender.ReplyError(method, ids, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[JobMessageHandler] {method} failed: {ex}");
            _sender.ReplyError(method, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
