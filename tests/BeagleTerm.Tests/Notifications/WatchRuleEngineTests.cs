using BeagleTerm.Notifications;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Notifications;

public class WatchRuleEngineTests
{
    private readonly WatchRuleEngine _engine = new();

    private static WatchRule SimpleRule(string id = "test-rule", string regex = @"ERROR: (?<msg>.+)",
        string? toolMatcher = null, bool enabled = true) => new()
    {
        Id = id,
        Name = "Test Rule",
        ToolMatcher = toolMatcher,
        IsBuiltIn = false,
        Enabled = enabled,
        Patterns =
        [
            new WatchPattern
            {
                Regex = regex,
                Severity = NotificationSeverity.Error,
                TitleTemplate = "Error Found",
                MessageTemplate = "{msg}"
            }
        ]
    };

    private List<Notification> Collect()
    {
        var list = new List<Notification>();
        _engine.NotificationProduced += n => list.Add(n);
        return list;
    }

    [Fact]
    public void ProcessLine_MatchingPattern_EmitsNotification()
    {
        _engine.AddRule(SimpleRule());
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "ERROR: something broke");

        Assert.Single(notifications);
        Assert.Equal("Error Found", notifications[0].Title);
        Assert.Equal("something broke", notifications[0].Message);
        Assert.Equal(NotificationSeverity.Error, notifications[0].Severity);
        Assert.Equal("src1", notifications[0].SourceId);
        Assert.Equal(NotificationSource.BackgroundProcess, notifications[0].Source);
        Assert.Equal("test-rule", notifications[0].TriggeredByRuleId);
    }

    [Fact]
    public void ProcessLine_NoMatch_EmitsNothing()
    {
        _engine.AddRule(SimpleRule());
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "INFO: all good");

        Assert.Empty(notifications);
    }

    [Fact]
    public void ProcessLine_EmptyOrNullLine_Skipped()
    {
        _engine.AddRule(SimpleRule());
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "cmd", "");
        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "cmd", null!);

        Assert.Empty(notifications);
    }

    [Fact]
    public void ProcessLine_DisabledRule_DoesNotMatch()
    {
        _engine.AddRule(SimpleRule(enabled: false));
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "ERROR: something broke");

        Assert.Empty(notifications);
    }

    [Fact]
    public void ProcessLine_ToolMatcher_FiltersOnCommand()
    {
        _engine.AddRule(SimpleRule(toolMatcher: "dotnet"));
        var notifications = Collect();

        // Command does not contain "dotnet" -- should not match
        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "cargo build", "ERROR: missing crate");
        Assert.Empty(notifications);

        // Command contains "dotnet" -- should match
        _engine.ProcessLine("src2", NotificationSource.BackgroundProcess, "dotnet build", "ERROR: missing ref");
        Assert.Single(notifications);
    }

    [Fact]
    public void ProcessLine_ToolMatcher_NullCommand_DoesNotMatch()
    {
        _engine.AddRule(SimpleRule(toolMatcher: "dotnet"));
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, null, "ERROR: something");

        Assert.Empty(notifications);
    }

    [Fact]
    public void ProcessLine_GenericRule_SkipsPtySessions()
    {
        // Generic rules (no ToolMatcher) skip PTY sessions to avoid noisy duplicates
        _engine.AddRule(SimpleRule(toolMatcher: null));
        var notifications = Collect();

        _engine.ProcessLine("pty1", NotificationSource.PtySession, null, "ERROR: from pty");
        Assert.Empty(notifications);

        // Same rule matches background processes
        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "ERROR: from background");
        Assert.Single(notifications);
    }

    [Fact]
    public void ProcessLine_Deduplication_SuppressesSameRuleAndSource()
    {
        _engine.AddRule(SimpleRule());
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "ERROR: first");
        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "ERROR: second");

        // Second should be suppressed within deduplication window
        Assert.Single(notifications);
        Assert.Equal("first", notifications[0].Message);
    }

    [Fact]
    public void ProcessLine_Deduplication_DifferentSources_BothFire()
    {
        _engine.AddRule(SimpleRule());
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "ERROR: from src1");
        _engine.ProcessLine("src2", NotificationSource.BackgroundProcess, "build", "ERROR: from src2");

        Assert.Equal(2, notifications.Count);
    }

    [Fact]
    public void ProcessLine_MultipleRules_AllEvaluated()
    {
        _engine.AddRule(SimpleRule("rule-a", @"WARN: (?<msg>.+)"));
        _engine.AddRule(SimpleRule("rule-b", @"ERROR: (?<msg>.+)"));
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "build", "ERROR: broken");

        // Only rule-b matches
        Assert.Single(notifications);
        Assert.Equal("rule-b", notifications[0].TriggeredByRuleId);
    }

    [Fact]
    public void ProcessLine_MultiplePatterns_OnlyFirstMatchFires()
    {
        var rule = new WatchRule
        {
            Id = "multi-pattern",
            Name = "Multi Pattern",
            Patterns =
            [
                new WatchPattern
                {
                    Regex = @"error",
                    Severity = NotificationSeverity.Error,
                    TitleTemplate = "Pattern 1",
                    MessageTemplate = "First match"
                },
                new WatchPattern
                {
                    Regex = @"error",
                    Severity = NotificationSeverity.Warning,
                    TitleTemplate = "Pattern 2",
                    MessageTemplate = "Second match"
                }
            ]
        };
        _engine.AddRule(rule);
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, null, "error happened");

        Assert.Single(notifications);
        Assert.Equal("Pattern 1", notifications[0].Title);
    }

    [Fact]
    public void ProcessLine_TemplateExpansion_NamedGroups()
    {
        var rule = new WatchRule
        {
            Id = "template-test",
            Name = "Template Test",
            Patterns =
            [
                new WatchPattern
                {
                    Regex = @"(?<file>\S+):(?<line>\d+) (?<msg>.+)",
                    Severity = NotificationSeverity.Error,
                    TitleTemplate = "Error in {file}",
                    MessageTemplate = "Line {line}: {msg}"
                }
            ]
        };
        _engine.AddRule(rule);
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, null, "main.cs:42 null ref");

        Assert.Single(notifications);
        Assert.Equal("Error in main.cs", notifications[0].Title);
        Assert.Equal("Line 42: null ref", notifications[0].Message);
    }

    [Fact]
    public void ProcessLine_TemplateExpansion_CommandPlaceholder()
    {
        var rule = new WatchRule
        {
            Id = "cmd-template",
            Name = "Cmd Template",
            Patterns =
            [
                new WatchPattern
                {
                    Regex = @"done",
                    Severity = NotificationSeverity.Success,
                    TitleTemplate = "Done",
                    MessageTemplate = "Command '{command}' finished"
                }
            ]
        };
        _engine.AddRule(rule);
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, "dotnet build", "done");

        Assert.Single(notifications);
        Assert.Equal("Command 'dotnet build' finished", notifications[0].Message);
    }

    [Fact]
    public void ProcessLine_PayloadParser_Invoked()
    {
        var rule = new WatchRule
        {
            Id = "payload-test",
            Name = "Payload Test",
            Patterns =
            [
                new WatchPattern
                {
                    Regex = @"(?<passed>\d+) passed; (?<failed>\d+) failed",
                    Severity = NotificationSeverity.Success,
                    TitleTemplate = "Results",
                    MessageTemplate = "{passed} passed",
                    PayloadParser = m =>
                    {
                        int.TryParse(m.Groups["passed"].Value, out var passed);
                        int.TryParse(m.Groups["failed"].Value, out var failed);
                        return new TestResultPayload(passed, failed);
                    }
                }
            ]
        };
        _engine.AddRule(rule);
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, null, "10 passed; 2 failed");

        Assert.Single(notifications);
        var payload = Assert.IsType<TestResultPayload>(notifications[0].Payload);
        Assert.Equal(10, payload.Passed);
        Assert.Equal(2, payload.Failed);
    }

    [Fact]
    public void AddRule_OverwritesExistingById()
    {
        _engine.AddRule(SimpleRule("same-id", @"FIRST"));
        _engine.AddRule(SimpleRule("same-id", @"SECOND"));

        Assert.Single(_engine.Rules);
        Assert.Equal("SECOND", _engine.Rules["same-id"].Patterns[0].Regex);
    }

    [Fact]
    public void RemoveRule_RemovesById()
    {
        _engine.AddRule(SimpleRule("to-remove"));
        Assert.True(_engine.Rules.ContainsKey("to-remove"));

        _engine.RemoveRule("to-remove");
        Assert.False(_engine.Rules.ContainsKey("to-remove"));
    }

    [Fact]
    public void RemoveRule_NonexistentId_NoOp()
    {
        _engine.RemoveRule("does-not-exist");
        Assert.Empty(_engine.Rules);
    }

    [Fact]
    public void SetRuleEnabled_TogglesEnabledFlag()
    {
        _engine.AddRule(SimpleRule("toggle-rule", enabled: true));
        Assert.True(_engine.Rules["toggle-rule"].Enabled);

        _engine.SetRuleEnabled("toggle-rule", false);
        Assert.False(_engine.Rules["toggle-rule"].Enabled);

        _engine.SetRuleEnabled("toggle-rule", true);
        Assert.True(_engine.Rules["toggle-rule"].Enabled);
    }

    [Fact]
    public void SetRuleEnabled_NonexistentId_NoOp()
    {
        _engine.SetRuleEnabled("nope", true);
        Assert.Empty(_engine.Rules);
    }

    [Fact]
    public void PruneDeduplicationMap_RemovesStaleEntries()
    {
        var time = new FakeTimeProvider();
        var engine = new WatchRuleEngine(time);
        engine.AddRule(SimpleRule());
        var produced = 0;
        engine.NotificationProduced += _ => produced++;
        void Fails(string source) => engine.ProcessLine(source, NotificationSource.BackgroundProcess, "build", "ERROR: x");

        Fails("old");
        time.Advance(TimeSpan.FromSeconds(11));
        Fails("fresh");
        engine.PruneDeduplicationMap();

        Assert.Equal(1, engine.Remembered);
        Fails("fresh"); // still remembered, so a repeat stays quiet
        Assert.Equal(2, produced);
    }

    [Fact]
    public void ProcessLine_RegexIsCaseInsensitive()
    {
        _engine.AddRule(SimpleRule(regex: @"error: (?<msg>.+)"));
        var notifications = Collect();

        _engine.ProcessLine("src1", NotificationSource.BackgroundProcess, null, "Error: case test");

        Assert.Single(notifications);
        Assert.Equal("case test", notifications[0].Message);
    }
}
