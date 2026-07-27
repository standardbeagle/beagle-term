using BeagleTerm.Notifications;
using Xunit;

namespace BeagleTerm.Tests.Notifications;

public class PipeRouterTests
{
    private readonly PipeRouter _router = new();

    private static Notification MakeNotification(
        NotificationSeverity severity = NotificationSeverity.Error,
        NotificationSource source = NotificationSource.BackgroundProcess,
        string sourceId = "src1",
        string? ruleId = null) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12],
        SourceId = sourceId,
        Source = source,
        Severity = severity,
        Title = "Test",
        Message = "Test message",
        TriggeredByRuleId = ruleId
    };

    private static PipeRoute MakeRoute(
        string id = "route1",
        NotificationSeverity? minSeverity = null,
        NotificationSource? sourceFilter = null,
        string? sourceIdFilter = null,
        string? watchRuleIdFilter = null,
        bool enabled = true) => new()
    {
        Id = id,
        Name = "Test Route",
        MinSeverity = minSeverity,
        SourceFilter = sourceFilter,
        SourceIdFilter = sourceIdFilter,
        WatchRuleIdFilter = watchRuleIdFilter,
        Target = new PtyPipeTarget("pty-1"),
        Enabled = enabled
    };

    private List<(PipeRoute Route, string Message)> CollectRouted()
    {
        var list = new List<(PipeRoute, string)>();
        _router.MessageRouted += (route, msg) => list.Add((route, msg));
        return list;
    }

    [Fact]
    public void Evaluate_MatchingRoute_FiresMessageRouted()
    {
        _router.AddRoute(MakeRoute());
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification());

        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_DisabledRoute_DoesNotFire()
    {
        _router.AddRoute(MakeRoute(enabled: false));
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification());

        Assert.Empty(routed);
    }

    [Fact]
    public void Evaluate_MinSeverityFilter_FiltersLowSeverity()
    {
        _router.AddRoute(MakeRoute(minSeverity: NotificationSeverity.Error));
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification(severity: NotificationSeverity.Info));
        Assert.Empty(routed);

        _router.Evaluate(MakeNotification(severity: NotificationSeverity.Error));
        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_SourceFilter_MatchesExactSource()
    {
        _router.AddRoute(MakeRoute(sourceFilter: NotificationSource.PtySession));
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification(source: NotificationSource.BackgroundProcess));
        Assert.Empty(routed);

        _router.Evaluate(MakeNotification(source: NotificationSource.PtySession));
        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_SourceIdFilter_MatchesExactSourceId()
    {
        _router.AddRoute(MakeRoute(sourceIdFilter: "proc-42"));
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification(sourceId: "proc-99"));
        Assert.Empty(routed);

        _router.Evaluate(MakeNotification(sourceId: "proc-42"));
        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_WatchRuleIdFilter_MatchesExactRuleId()
    {
        _router.AddRoute(MakeRoute(watchRuleIdFilter: "builtin:build-error"));
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification(ruleId: "builtin:test-result"));
        Assert.Empty(routed);

        _router.Evaluate(MakeNotification(ruleId: "builtin:build-error"));
        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_CombinedFilters_AllMustMatch()
    {
        _router.AddRoute(MakeRoute(
            minSeverity: NotificationSeverity.Warning,
            sourceFilter: NotificationSource.BackgroundProcess,
            sourceIdFilter: "bg-1"));
        var routed = CollectRouted();

        // Matches severity and source but wrong sourceId
        _router.Evaluate(MakeNotification(
            severity: NotificationSeverity.Error,
            source: NotificationSource.BackgroundProcess,
            sourceId: "bg-2"));
        Assert.Empty(routed);

        // All filters match
        _router.Evaluate(MakeNotification(
            severity: NotificationSeverity.Error,
            source: NotificationSource.BackgroundProcess,
            sourceId: "bg-1"));
        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_CircularDependencyPrevention_BlocksPipeOriginatedSources()
    {
        _router.AddRoute(MakeRoute());
        _router.MarkPipeOriginated("piped-src");
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification(sourceId: "piped-src"));

        Assert.Empty(routed);
    }

    [Fact]
    public void Evaluate_CircularDependencyPrevention_AllowsNonPipeOriginatedSources()
    {
        _router.AddRoute(MakeRoute());
        _router.MarkPipeOriginated("piped-src");
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification(sourceId: "normal-src"));

        Assert.Single(routed);
    }

    [Fact]
    public void Evaluate_RateLimiting_DisablesRouteAfterExceedingLimit()
    {
        _router.AddRoute(MakeRoute("rate-test"));
        var routed = CollectRouted();

        // Fire 11 notifications rapidly (limit is 10 per 5s window)
        for (int i = 0; i < 11; i++)
        {
            _router.Evaluate(MakeNotification(sourceId: $"src-{i}"));
        }

        // Should have at most 10 (rate limit)
        Assert.True(routed.Count <= 10, $"Expected at most 10 routed, got {routed.Count}");

        // Route should be auto-disabled
        Assert.False(_router.Routes["rate-test"].Enabled);
    }

    [Fact]
    public void Evaluate_MessageTemplate_ExpandsPlaceholders()
    {
        var route = new PipeRoute
        {
            Id = "template-route",
            Name = "Template Route",
            Target = new PtyPipeTarget("pty-1"),
            MessageTemplate = "[{severity}] {title}: {message} (from {source}/{sourceId})"
        };
        _router.AddRoute(route);
        var routed = CollectRouted();

        var notification = new Notification
        {
            Id = "abc",
            SourceId = "bg-1",
            Source = NotificationSource.BackgroundProcess,
            Severity = NotificationSeverity.Error,
            Title = "Build Failed",
            Message = "missing ref"
        };
        _router.Evaluate(notification);

        Assert.Single(routed);
        Assert.Equal("[Error] Build Failed: missing ref (from BackgroundProcess/bg-1)", routed[0].Message);
    }

    [Fact]
    public void Evaluate_DefaultMessageTemplate_UsesDefaultFormat()
    {
        _router.AddRoute(MakeRoute());
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification());

        Assert.Single(routed);
        Assert.Equal("Test: Test message", routed[0].Message);
    }

    [Fact]
    public void AddRoute_OverwritesExistingById()
    {
        _router.AddRoute(MakeRoute("same-id", sourceIdFilter: "a"));
        _router.AddRoute(MakeRoute("same-id", sourceIdFilter: "b"));

        Assert.Single(_router.Routes);
        Assert.Equal("b", _router.Routes["same-id"].SourceIdFilter);
    }

    [Fact]
    public void RemoveRoute_RemovesById()
    {
        _router.AddRoute(MakeRoute("to-remove"));
        Assert.True(_router.Routes.ContainsKey("to-remove"));

        _router.RemoveRoute("to-remove");
        Assert.False(_router.Routes.ContainsKey("to-remove"));
    }

    [Fact]
    public void RemoveRoute_NonexistentId_NoOp()
    {
        _router.RemoveRoute("does-not-exist");
        Assert.Empty(_router.Routes);
    }

    [Fact]
    public void Evaluate_MultipleRoutes_AllMatchingFire()
    {
        _router.AddRoute(MakeRoute("route-a"));
        _router.AddRoute(MakeRoute("route-b"));
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification());

        Assert.Equal(2, routed.Count);
    }

    [Fact]
    public void Evaluate_NoRoutes_NoEvents()
    {
        var routed = CollectRouted();

        _router.Evaluate(MakeNotification());

        Assert.Empty(routed);
    }

    [Fact]
    public void PipeTargetTypes_Instantiate()
    {
        var pty = new PtyPipeTarget("pty-1");
        Assert.Equal("pty-1", pty.SessionId);

        var claude = new ClaudePipeTarget("claude-1");
        Assert.Equal("claude-1", claude.SessionId);

        var cmd = new CommandPipeTarget("echo {message}");
        Assert.Equal("echo {message}", cmd.CommandTemplate);
    }
}
