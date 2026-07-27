namespace BeagleTerm.App.Handlers;

/// <summary>
/// Identifies the backend origin of every notification sent to the frontend.
/// Carried on all sm:output, sm:object, sm:error, sm:complete, process:output,
/// and process:exited messages so the frontend can route by tuple rather than by
/// GUI focus state.
///
/// Fields that are known only on the frontend (processId, desktopId) are deferred
/// to DESIGN-1b and set by the frontend dispatcher after matching the sessionId.
/// </summary>
/// <param name="SessionId">
/// The session manager ID assigned at sm:connect (equals sessionManagerId in the
/// frontend). Guaranteed to be non-null on every forwarded notification. Identifies
/// which remote (or local) session emitted the output.
/// </param>
/// <param name="ExecutionId">
/// The execution ID assigned by the session server at sm.exec / process.spawn time.
/// May be null for notifications that are not tied to a specific execution (e.g.,
/// process:exited from an autonomous process).
/// </param>
public sealed record CorrelationTuple(string SessionId, string? ExecutionId)
{
    /// <summary>
    /// Merges a <see cref="CorrelationTuple"/> into an existing payload dictionary.
    /// Only sets fields that are not already present, preserving any richer values
    /// the session server included in the original notification.
    /// </summary>
    public void MergeInto(Dictionary<string, object?> payload)
    {
        if (!payload.ContainsKey("sessionId"))
            payload["sessionId"] = SessionId;
        if (ExecutionId is not null && !payload.ContainsKey("executionId"))
            payload["executionId"] = ExecutionId;
    }
}
