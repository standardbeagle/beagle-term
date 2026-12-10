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

/// <summary>
/// What the notification asks of the user — the axis that decides how loudly it arrives.
///
/// <para>
/// Severity says how bad something is; this says what to DO about it, and they are not the same
/// question. A failed connection and a forwarded port can share a severity and still deserve
/// opposite treatment. Rendering everything as a five-second toast collapsed the distinction:
/// fifteen port events and six startup reconnects arrived in the same shape as a decision that
/// stops work.
/// </para>
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotificationDemand
{
    /// <summary>
    /// State, not an event — a listener appearing, a status changing. Belongs in the drawer or
    /// the sidebar that already shows that state, and never interrupts.
    /// </summary>
    Ambient,

    /// <summary>
    /// The result of something the user did. Worth one line, and worth COLLAPSING: six hosts
    /// reconnecting is one outcome with a count, not six announcements.
    /// </summary>
    Outcome,

    /// <summary>
    /// Something failed and the choice is the user's. Blocks the element it belongs to when that
    /// element is focused — a decision that can be scrolled past is one that gets missed — and
    /// on a background tab surfaces as a dismissable notification that says where to look.
    /// Never silently auto-dismissed.
    /// </summary>
    Decide,

    /// <summary>
    /// Nothing proceeds until the user acts: a permission prompt, an agent waiting for input.
    /// Routed to the attention path (tab flash, taskbar, tray) rather than the toast path.
    /// </summary>
    Blocked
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
    /// What this asks of the user. Defaults to <see cref="NotificationDemand.Outcome"/>, the
    /// safe middle: visible and collapsible, but never blocking.
    /// </summary>
    public NotificationDemand Demand { get; init; } = NotificationDemand.Outcome;

    /// <summary>
    /// Notifications sharing this key collapse into one entry with a count instead of arriving
    /// separately — "3 ports forwarded on basebox" rather than three toasts shoving each other
    /// off screen.
    ///
    /// <para>
    /// Assigned by the PRODUCER, because only the producer knows what makes two events the same
    /// event: port forwards group by host, startup reconnects group by the fact that they are
    /// one startup. Deriving it in the frontend from source+sourceId would group by whatever the
    /// ids happened to be, which is not the same question. Null means "do not collapse".
    /// </para>
    /// </summary>
    public string? GroupKey { get; init; }

    /// <summary>
    /// One fact, one entry: a notification raised again under the same key REPLACES the earlier
    /// entry in the window's feed (counted, moved to the top) and updates its toast in place,
    /// with no time window — unlike <see cref="GroupKey"/>, which merges a burst. Set it when a
    /// producer can report the same thing repeatedly (a capture loop's screenshots). Null means
    /// every raise is its own entry.
    /// </summary>
    public string? DedupeKey { get; init; }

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
