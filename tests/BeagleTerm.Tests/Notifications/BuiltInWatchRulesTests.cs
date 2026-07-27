using BeagleTerm.Notifications;
using Xunit;

namespace BeagleTerm.Tests.Notifications;

/// <summary>
/// Verifies that all built-in watch rules are registered and match their expected patterns.
/// </summary>
[Collection("TimingSensitive")]
public class BuiltInWatchRulesTests
{
    private readonly WatchRuleEngine _engine = new();

    public BuiltInWatchRulesTests()
    {
        BuiltInWatchRules.Register(_engine);
    }

    private List<Notification> Collect()
    {
        var list = new List<Notification>();
        _engine.NotificationProduced += n => list.Add(n);
        return list;
    }

    [Fact]
    public void Register_AddsAllExpectedRules()
    {
        var expectedIds = new[]
        {
            "builtin:dev-server",
            "builtin:vite-hmr",
            "builtin:build-error",
            "builtin:test-result",
            "builtin:test-failure",
            "builtin:tsc-error",
            "builtin:dotnet-build-success",
            "builtin:dotnet-build-error",
            "builtin:cargo-error",
            "builtin:cargo-test",
            "builtin:stdin-prompt"
        };

        foreach (var id in expectedIds)
        {
            Assert.True(_engine.Rules.ContainsKey(id), $"Missing built-in rule: {id}");
            Assert.True(_engine.Rules[id].IsBuiltIn, $"Rule {id} should be marked IsBuiltIn");
            Assert.True(_engine.Rules[id].Enabled, $"Rule {id} should be enabled by default");
        }

        Assert.Equal(expectedIds.Length, _engine.Rules.Count);
    }

    [Fact]
    public void DevServerRule_MatchesLocalUrl()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "  Local:   http://localhost:5173/");

        Assert.Single(notifications);
        Assert.Equal("Server Ready", notifications[0].Title);
        Assert.Contains("http://localhost:5173/", notifications[0].Message);
        var payload = Assert.IsType<ServerReadyPayload>(notifications[0].Payload);
        Assert.Equal("http://localhost:5173/", payload.Url);
        Assert.Equal(5173, payload.Port);
    }

    [Fact]
    public void DevServerRule_MatchesHttpsUrl()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "  Local:   https://localhost:3000/");

        Assert.Single(notifications);
        var payload = Assert.IsType<ServerReadyPayload>(notifications[0].Payload);
        Assert.Equal("https://localhost:3000/", payload.Url);
        Assert.Equal(3000, payload.Port);
    }

    [Fact]
    public void ViteHmrRule_MatchesHmrUpdate()
    {
        var notifications = Collect();

        // Requires ToolMatcher = "vite"
        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "pnpm vite dev", "hmr update /src/App.svelte");

        Assert.Single(notifications);
        Assert.Equal("HMR Update", notifications[0].Title);
        Assert.Contains("/src/App.svelte", notifications[0].Message);
    }

    [Fact]
    public void ViteHmrRule_DoesNotMatch_WrongTool()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "webpack dev", "hmr update /src/App.svelte");

        Assert.Empty(notifications);
    }

    [Fact]
    public void BuildErrorRule_MatchesGenericError()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "error: undefined variable 'x'");

        Assert.Single(notifications);
        Assert.Equal("Build Error", notifications[0].Title);
        Assert.IsType<CompilationErrorPayload>(notifications[0].Payload);
    }

    [Fact]
    public void TestResultRule_MatchesPassedAndFailed()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "Tests 15 passed, 3 failed");

        Assert.Single(notifications);
        Assert.Equal("Test Results", notifications[0].Title);
        var payload = Assert.IsType<TestResultPayload>(notifications[0].Payload);
        Assert.Equal(15, payload.Passed);
        Assert.Equal(3, payload.Failed);
    }

    [Fact]
    public void TestFailureRule_MatchesFailLine()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "FAIL src/utils.test.ts");

        Assert.Single(notifications);
        Assert.Equal("Test Failed", notifications[0].Title);
        Assert.Equal(NotificationSeverity.Error, notifications[0].Severity);
        var payload = Assert.IsType<TestResultPayload>(notifications[0].Payload);
        Assert.Equal("src/utils.test.ts", payload.File);
    }

    [Fact]
    public void TypeScriptErrorRule_MatchesTscOutput()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "npx tsc --watch",
            "src/index.ts(10,5): error TS2304: Cannot find name 'foo'");

        // The generic build-error rule also matches "error" lines, so filter to tsc-specific
        var tscNotification = Assert.Single(notifications, n => n.TriggeredByRuleId == "builtin:tsc-error");
        Assert.Equal("TypeScript Error TS2304", tscNotification.Title);
        var payload = Assert.IsType<CompilationErrorPayload>(tscNotification.Payload);
        Assert.Equal("src/index.ts", payload.File);
        Assert.Equal(10, payload.Line);
        Assert.Equal(5, payload.Column);
        Assert.Equal("TS2304", payload.Code);
        Assert.Equal("Cannot find name 'foo'", payload.ErrorMessage);
    }

    [Fact]
    public void DotnetBuildSuccessRule_MatchesBuildSucceeded()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "dotnet build",
            "Build succeeded.");

        Assert.Single(notifications);
        Assert.Equal("Build Succeeded", notifications[0].Title);
        Assert.Equal(NotificationSeverity.Success, notifications[0].Severity);
        var payload = Assert.IsType<BuildResultPayload>(notifications[0].Payload);
        Assert.True(payload.Success);
        Assert.Equal("dotnet", payload.Tool);
    }

    [Fact]
    public void DotnetBuildErrorRule_MatchesCsError()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "dotnet build",
            "error CS0246: The type or namespace name 'Foo' could not be found");

        // The generic build-error rule also matches, so filter to dotnet-specific
        var dotnetNotification = Assert.Single(notifications, n => n.TriggeredByRuleId == "builtin:dotnet-build-error");
        Assert.Equal("Build Error CS0246", dotnetNotification.Title);
        Assert.Equal(NotificationSeverity.Error, dotnetNotification.Severity);
    }

    [Fact]
    public void CargoBuildErrorRule_MatchesRustError()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "cargo build",
            "error[E0308]: mismatched types");

        // The generic build-error rule also matches, so filter to cargo-specific
        var cargoNotification = Assert.Single(notifications, n => n.TriggeredByRuleId == "builtin:cargo-error");
        Assert.Equal("Compile Error E0308", cargoNotification.Title);
        var payload = Assert.IsType<CompilationErrorPayload>(cargoNotification.Payload);
        Assert.Equal("E0308", payload.Code);
        Assert.Equal("mismatched types", payload.ErrorMessage);
    }

    [Fact]
    public void CargoTestResultRule_MatchesCargoTestOutput()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, "cargo test",
            "test result: ok. 25 passed; 0 failed; 0 ignored");

        Assert.Single(notifications);
        Assert.Equal("Test Results", notifications[0].Title);
        var payload = Assert.IsType<TestResultPayload>(notifications[0].Payload);
        Assert.Equal(25, payload.Passed);
        Assert.Equal(0, payload.Failed);
    }

    [Fact]
    public void StdinPromptRule_MatchesPromptPatterns()
    {
        var prompts = new[]
        {
            "Waiting for input",
            "Press any key to continue",
            "Enter password:",
            "Continue? [Y/n]",
            "Overwrite? [y/N]"
        };

        foreach (var prompt in prompts)
        {
            var engine = new WatchRuleEngine();
            BuiltInWatchRules.Register(engine);
            var notifications = new List<Notification>();
            engine.NotificationProduced += n => notifications.Add(n);

            engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, prompt);

            Assert.True(notifications.Count > 0, $"StdinPromptRule should match: '{prompt}'");
            // At least one notification should have InputRequired severity
            Assert.Contains(notifications, n => n.Severity == NotificationSeverity.InputRequired);
        }
    }

    [Fact]
    public void StdinPromptRule_MatchesYesNo()
    {
        var notifications = Collect();

        _engine.ProcessLine("bg1", NotificationSource.BackgroundProcess, null, "Do you want to continue? y/n");

        Assert.Single(notifications);
        Assert.Equal(NotificationSeverity.InputRequired, notifications[0].Severity);
        Assert.Equal("Input Required", notifications[0].Title);
        var payload = Assert.IsType<StdinRequestPayload>(notifications[0].Payload);
        Assert.Equal("y/n", payload.PromptText);
    }
}
