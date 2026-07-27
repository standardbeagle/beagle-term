using System.Collections.Concurrent;

namespace BeagleTerm.Notifications;

// --- Pipe Target types ---

public abstract record PipeTarget;
public sealed record PtyPipeTarget(string SessionId) : PipeTarget;
public sealed record ClaudePipeTarget(string SessionId) : PipeTarget;
public sealed record CommandPipeTarget(string CommandTemplate) : PipeTarget;

/// <summary>
/// A route that forwards matching notifications to a target.
/// </summary>
public sealed record PipeRoute
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public NotificationSeverity? MinSeverity { get; init; }
    public NotificationSource? SourceFilter { get; init; }
    public string? SourceIdFilter { get; init; }
    public string? WatchRuleIdFilter { get; init; }
    public required PipeTarget Target { get; init; }
    public string MessageTemplate { get; init; } = "{title}: {message}";
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// Routes notifications to targets (PTY sessions, Claude, commands).
/// Includes circular dependency prevention and rate limiting.
/// </summary>
public sealed class PipeRouter
{
    private readonly ConcurrentDictionary<string, PipeRoute> _routes = new();

    // Circular dependency prevention: track which sources originated from piping
    private readonly ConcurrentDictionary<string, bool> _pipeOriginatedSources = new();

    // Rate limiting: track fire count per route in the current window
    private readonly ConcurrentDictionary<string, (int Count, DateTime WindowStart)> _rateLimits = new();
    private const int MaxFiresPerWindow = 10;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Fired when a pipe route produces a message to be delivered to a target.
    /// The handler receives (route, formattedMessage) and is responsible for delivery.
    /// </summary>
    public event Action<PipeRoute, string>? MessageRouted;

    public IReadOnlyDictionary<string, PipeRoute> Routes => _routes;

    public void AddRoute(PipeRoute route)
    {
        _routes[route.Id] = route;
    }

    public void RemoveRoute(string routeId)
    {
        _routes.TryRemove(routeId, out _);
    }

    /// <summary>
    /// Mark a source ID as pipe-originated (to prevent circular piping).
    /// </summary>
    public void MarkPipeOriginated(string sourceId)
    {
        _pipeOriginatedSources[sourceId] = true;
    }

    /// <summary>
    /// Evaluate a notification against all active routes and fire matching ones.
    /// </summary>
    public void Evaluate(Notification notification)
    {
        // Circular dependency prevention: don't route notifications from piped sources
        if (_pipeOriginatedSources.ContainsKey(notification.SourceId))
            return;

        foreach (var route in _routes.Values)
        {
            if (!route.Enabled)
                continue;

            if (!MatchesRoute(notification, route))
                continue;

            // Rate limiting
            if (!CheckAndUpdateRateLimit(route.Id))
                continue;

            var message = FormatMessage(route.MessageTemplate, notification);
            MessageRouted?.Invoke(route, message);
        }
    }

    private static bool MatchesRoute(Notification notification, PipeRoute route)
    {
        // Min severity filter
        if (route.MinSeverity.HasValue && notification.Severity < route.MinSeverity.Value)
            return false;

        // Source type filter
        if (route.SourceFilter.HasValue && notification.Source != route.SourceFilter.Value)
            return false;

        // Source ID filter
        if (route.SourceIdFilter is not null && notification.SourceId != route.SourceIdFilter)
            return false;

        // Watch rule ID filter
        if (route.WatchRuleIdFilter is not null && notification.TriggeredByRuleId != route.WatchRuleIdFilter)
            return false;

        return true;
    }

    private bool CheckAndUpdateRateLimit(string routeId)
    {
        var now = DateTime.UtcNow;

        if (_rateLimits.TryGetValue(routeId, out var entry))
        {
            if (now - entry.WindowStart > RateLimitWindow)
            {
                // Reset window
                _rateLimits[routeId] = (1, now);
                return true;
            }

            if (entry.Count >= MaxFiresPerWindow)
            {
                // Auto-disable route after exceeding rate limit
                if (_routes.TryGetValue(routeId, out var route))
                {
                    _routes[routeId] = route with { Enabled = false };
                }
                return false;
            }

            _rateLimits[routeId] = (entry.Count + 1, entry.WindowStart);
            return true;
        }

        _rateLimits[routeId] = (1, now);
        return true;
    }

    private static string FormatMessage(string template, Notification notification)
    {
        return template
            .Replace("{title}", notification.Title)
            .Replace("{message}", notification.Message)
            .Replace("{severity}", notification.Severity.ToString())
            .Replace("{source}", notification.Source.ToString())
            .Replace("{sourceId}", notification.SourceId);
    }
}
