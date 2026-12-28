using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace BeagleTerm.Notifications;

/// <summary>
/// A pattern within a watch rule that matches a specific line of output.
/// </summary>
public sealed record WatchPattern
{
    public required string Regex { get; init; }
    public required NotificationSeverity Severity { get; init; }
    public required string TitleTemplate { get; init; }
    public required string MessageTemplate { get; init; }
    public TimeSpan? AutoDismissAfter { get; init; }

    /// <summary>
    /// What a match asks of the user. Defaults to <see cref="NotificationDemand.Outcome"/> —
    /// the result of something they ran, worth a line. Patterns that fire on CHURN rather than
    /// on an event (an HMR update every time a file is saved) should say
    /// <see cref="NotificationDemand.Ambient"/> so they stop interrupting. A pattern never says
    /// <see cref="NotificationDemand.Blocked"/>: whether a program is waiting on the user is the session
    /// daemon's verdict (<c>process.activity</c>), not something a regex over its output can know.
    /// </summary>
    public NotificationDemand Demand { get; init; } = NotificationDemand.Outcome;

    /// <summary>
    /// Optional function that extracts structured payload from regex match.
    /// </summary>
    public Func<Match, NotificationPayload?>? PayloadParser { get; init; }
}

/// <summary>
/// A watch rule groups patterns that apply to specific tools/commands.
/// </summary>
public sealed record WatchRule
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>
    /// Substring match against the running command. Null = match any command.
    /// </summary>
    public string? ToolMatcher { get; init; }

    public required IReadOnlyList<WatchPattern> Patterns { get; init; }
    public bool IsBuiltIn { get; init; }
    public bool Enabled { get; init; } = true;
}

/// <summary>
/// Engine that processes output lines against watch rules to produce notifications.
/// </summary>
public sealed class WatchRuleEngine(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, WatchRule> _rules = new();
    private readonly ConcurrentDictionary<string, Regex> _compiledRegexCache = new();

    // Deduplication: suppress same rule+source within this window
    private readonly ConcurrentDictionary<string, DateTime> _deduplicationMap = new();
    private static readonly TimeSpan DeduplicationWindow = TimeSpan.FromSeconds(2);
    private int _processLineCount;
    private const int PruneInterval = 100;

    /// <summary>How many rule and source pairs it remembers, to leave out repeats.</summary>
    internal int Remembered => _deduplicationMap.Count;

    public event Action<Notification>? NotificationProduced;

    public IReadOnlyDictionary<string, WatchRule> Rules => _rules;

    public void AddRule(WatchRule rule)
    {
        _rules[rule.Id] = rule;
    }

    public void RemoveRule(string ruleId)
    {
        _rules.TryRemove(ruleId, out _);
    }

    public void SetRuleEnabled(string ruleId, bool enabled)
    {
        if (_rules.TryGetValue(ruleId, out var rule))
        {
            _rules[ruleId] = rule with { Enabled = enabled };
        }
    }

    /// <summary>
    /// Process a single line of output from a source. Hot path — kept fast.
    /// </summary>
    public void ProcessLine(string sourceId, NotificationSource source, string? command, string line)
    {
        if (string.IsNullOrEmpty(line))
            return;

        // Periodic lock-free pruning of stale deduplication entries
        if (++_processLineCount % PruneInterval == 0)
            PruneDeduplicationMap();

        foreach (var rule in _rules.Values)
        {
            if (!rule.Enabled)
                continue;

            // Generic rules (no ToolMatcher) only apply to background processes/jobs,
            // not PTY streams — users see PTY output directly in xterm, so notifications
            // are redundant and noisy (e.g. BuildErrorRule false-positives from Claude CLI).
            if (rule.ToolMatcher is null && source == NotificationSource.PtySession)
                continue;

            // Tool matching: if rule specifies a tool, the command must contain it
            if (rule.ToolMatcher is not null && command is not null)
            {
                if (!command.Contains(rule.ToolMatcher, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            else if (rule.ToolMatcher is not null && command is null)
            {
                continue; // Rule requires a tool match but no command is available
            }

            foreach (var pattern in rule.Patterns)
            {
                var regex = GetOrCompileRegex(pattern.Regex);
                var match = regex.Match(line);
                if (!match.Success)
                    continue;

                // Deduplication check
                var dedupeKey = $"{rule.Id}:{sourceId}";
                var now = _clock.GetUtcNow().UtcDateTime;
                if (_deduplicationMap.TryGetValue(dedupeKey, out var lastFired))
                {
                    if (now - lastFired < DeduplicationWindow)
                        continue;
                }
                _deduplicationMap[dedupeKey] = now;

                // Build notification
                var title = ExpandTemplate(pattern.TitleTemplate, match, command);
                var message = ExpandTemplate(pattern.MessageTemplate, match, command);
                var payload = pattern.PayloadParser?.Invoke(match);

                var notification = new Notification
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    SourceId = sourceId,
                    Source = source,
                    Severity = pattern.Severity,
                    Title = title,
                    Message = message,
                    Payload = payload,
                    TriggeredByRuleId = rule.Id,
                    AutoDismissAfter = pattern.AutoDismissAfter,
                    Demand = pattern.Demand,
                    // One rule firing repeatedly against one source is one situation, not N
                    // events: a dev server restarting five times should read "×5", not scroll
                    // the previous four off the screen.
                    GroupKey = $"watch:{rule.Id}:{sourceId}"
                };

                NotificationProduced?.Invoke(notification);

                // Only fire the first matching pattern per rule per line
                break;
            }
        }
    }

    /// <summary>
    /// Clean up stale deduplication entries periodically.
    /// </summary>
    public void PruneDeduplicationMap()
    {
        var cutoff = _clock.GetUtcNow().UtcDateTime - DeduplicationWindow * 5;
        foreach (var kvp in _deduplicationMap)
        {
            if (kvp.Value < cutoff)
                _deduplicationMap.TryRemove(kvp.Key, out _);
        }
    }

    // ReDoS guard. A pathological (catastrophic-backtracking) pattern runs for seconds, so
    // a 1s ceiling still aborts it promptly. The previous 50ms was far too tight: a normal
    // match completes in microseconds, but under CPU contention or the first RegexOptions.Compiled
    // JIT, a legitimate match could exceed 50ms and spuriously throw RegexMatchTimeoutException —
    // dropping real notifications under load (and flaking tests under parallelism).
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(1);

    private Regex GetOrCompileRegex(string pattern)
    {
        return _compiledRegexCache.GetOrAdd(pattern, p =>
            new Regex(p, RegexOptions.Compiled | RegexOptions.IgnoreCase, RegexMatchTimeout));
    }

    private static string ExpandTemplate(string template, Match match, string? command)
    {
        var result = template;

        // Replace named groups: {groupName}
        foreach (var groupName in match.Groups.Keys)
        {
            if (groupName == "0") continue;
            var value = match.Groups[groupName].Value;
            result = result.Replace($"{{{groupName}}}", value);
        }

        // Replace {command} with the running command
        if (command is not null)
            result = result.Replace("{command}", command);

        return result;
    }
}
