using System.Text.Json.Serialization;

namespace BeagleTerm.Notifications;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
    Error,
    InputRequired
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationSource
{
    BackgroundProcess,
    PtySession,
    PowerShellJob,
    ClaudeSession,
    WatchRule,
    PipeRoute
}

/// <summary>
/// A notification produced by the watch rule engine or system events.
/// </summary>
public sealed record Notification
{
    public required string Id { get; init; }
    public required string SourceId { get; init; }
    public required NotificationSource Source { get; init; }
    public required NotificationSeverity Severity { get; init; }
    public required string Title { get; init; }
    public required string Message { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Optional structured payload for rich rendering.
    /// </summary>
    public NotificationPayload? Payload { get; init; }

    /// <summary>
    /// If this notification was triggered by a watch rule, the rule's ID.
    /// </summary>
    public string? TriggeredByRuleId { get; init; }

    /// <summary>
    /// Auto-dismiss after this duration (null = manual dismiss only).
    /// </summary>
    public TimeSpan? AutoDismissAfter { get; init; }
}

// --- Payload subtypes ---

[JsonDerivedType(typeof(ServerReadyPayload), "serverReady")]
[JsonDerivedType(typeof(TestResultPayload), "testResult")]
[JsonDerivedType(typeof(CompilationErrorPayload), "compilationError")]
[JsonDerivedType(typeof(BuildResultPayload), "buildResult")]
[JsonDerivedType(typeof(StdinRequestPayload), "stdinRequest")]
public abstract record NotificationPayload;

public sealed record ServerReadyPayload(string Url, int? Port = null, string? Framework = null) : NotificationPayload;

public sealed record TestResultPayload(int Passed, int Failed, int Skipped = 0, string? Duration = null, string? File = null) : NotificationPayload;

public sealed record CompilationErrorPayload(string? File, int? Line, int? Column, string? Code, string ErrorMessage) : NotificationPayload;

public sealed record BuildResultPayload(bool Success, string? Tool = null, string? Duration = null) : NotificationPayload;

public sealed record StdinRequestPayload(string ProcessId, string PromptText) : NotificationPayload;
