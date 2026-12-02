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
            "builtin:vite-hmr"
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

    /// <summary>
    /// Builds, test runs and compiler errors are the session daemon's to recognise (SessionServer/Checks,
    /// docs/features/checks.md), from every byte a terminal writes. The GUI's rules that guessed at them
    /// from the lines it happened to see are gone: two owners of one question disagree.
    /// </summary>
    [Theory]
    [InlineData("Build succeeded.")]
    [InlineData("src/Foo.cs(10,5): error CS1002: ; expected")]
    [InlineData("src/a.ts(3,7): error TS2322: Type 'string' is not assignable to type 'number'.")]
    [InlineData("error[E0425]: cannot find value `x` in this scope")]
    [InlineData("test result: ok. 3 passed; 1 failed; 0 ignored")]
    [InlineData("Tests 10 passed, 2 failed")]
    [InlineData("FAIL src/a.test.ts")]
    public void NoBuiltInRule_RecognisesBuildsOrTests(string line)
    {
        var notifications = Collect();

        _engine.ProcessLine("p1", NotificationSource.PtySession, null, line);
        _engine.ProcessLine("p1", NotificationSource.BackgroundProcess, "dotnet build", line);
        _engine.ProcessLine("p1", NotificationSource.BackgroundProcess, "cargo test", line);

        Assert.Empty(notifications);
    }

    /// <summary>
    /// "Is this process waiting on the user?" belongs to the session daemon (ActivityClassifier), which
    /// reads the screen and the cursor and says when it is over. A rule that answered it from a line of
    /// output lit a working desktop orange whenever a program printed "y/n" without asking anything.
    /// No built-in rule may produce <see cref="NotificationDemand.Blocked"/> or an input request, from
    /// either source, whatever the line says.
    /// </summary>
    [Theory]
    [InlineData("Waiting for input")]
    [InlineData("Press any key to continue")]
    [InlineData("Enter password:")]
    [InlineData("Continue? [Y/n]")]
    [InlineData("Overwrite? [y/N]")]
    [InlineData("Do you want to continue? y/n")]
    [InlineData("  ⎿  grep -c 'y/n' transcript.jsonl → 27")]
    public void NoBuiltInRule_DecidesAProcessIsWaitingOnTheUser(string line)
    {
        var notifications = Collect();

        foreach (var source in new[] { NotificationSource.BackgroundProcess, NotificationSource.PtySession,
                     NotificationSource.PowerShellJob })
        {
            _engine.ProcessLine("p1", source, null, line);
            _engine.ProcessLine("p1", source, "claude", line);
        }

        Assert.DoesNotContain(notifications, n => n.Demand == NotificationDemand.Blocked);
        Assert.DoesNotContain(notifications, n => n.Severity == NotificationSeverity.InputRequired);
        Assert.DoesNotContain(notifications, n => n.Payload is StdinRequestPayload);
    }
}
