using Xunit;
using BeagleTerm.SessionServer;

// Namespace deliberately avoids ".SessionServer." — the fast gate filters that segment out,
// and this is a pure function that should run on every change. Matches AiSessionManagerTests.
namespace BeagleTerm.Tests.AiSession;

/// <summary>
/// Covers the BEAGLE_CLAUDE_PATH spawn override. The override was silently lost when the
/// process:spawn migration deleted ClaudeSession, which left the E2E suite unable to inject
/// mock-claude and therefore unable to assert the Claude chat path at all.
/// </summary>
public class AiCliOverrideTests
{
    private static Func<string, string?> Env(string? value) => _ => value;

    [Fact]
    public void Resolve_LeavesCommandUnchanged_WhenNoOverrideSet()
    {
        var (command, args) = AiCliOverride.Resolve("claude", ["--verbose"], Env(null));

        Assert.Equal("claude", command);
        Assert.Equal(["--verbose"], args);
    }

    [Fact]
    public void Resolve_LeavesCommandUnchanged_WhenOverrideIsBlank()
    {
        var (command, args) = AiCliOverride.Resolve("claude", ["--verbose"], Env("   "));

        Assert.Equal("claude", command);
        Assert.Equal(["--verbose"], args);
    }

    [Fact]
    public void Resolve_SubstitutesBareExecutable()
    {
        var (command, args) = AiCliOverride.Resolve(
            "claude", ["--print", "-"], Env("/opt/fake/claude"));

        Assert.Equal("/opt/fake/claude", command);
        Assert.Equal(["--print", "-"], args);
    }

    [Fact]
    public void Resolve_SplitsInterpreterAndPrependsScriptToArgs()
    {
        var (command, args) = AiCliOverride.Resolve(
            "claude", ["--output-format", "stream-json"], Env("node /tmp/mock-claude.js"));

        Assert.Equal("node", command);
        Assert.Equal(["/tmp/mock-claude.js", "--output-format", "stream-json"], args);
    }

    [Fact]
    public void Resolve_KeepsScriptPathIntact_WhenItContainsSpaces()
    {
        // Split on the FIRST space only: everything after the interpreter is one argument,
        // otherwise a Windows path like "C:\Program Files\..." is torn in half.
        var (command, args) = AiCliOverride.Resolve(
            "claude", [], Env(@"node C:\Program Files\mock claude.js"));

        Assert.Equal("node", command);
        Assert.Equal([@"C:\Program Files\mock claude.js"], args);
    }

    [Fact]
    public void Resolve_IgnoresOverrideForUnrelatedCommands()
    {
        var (command, args) = AiCliOverride.Resolve("bash", ["-lc", "echo hi"], Env("node /tmp/x.js"));

        Assert.Equal("bash", command);
        Assert.Equal(["-lc", "echo hi"], args);
    }

    [Fact]
    public void Resolve_MatchesCommandCaseInsensitively()
    {
        var (command, _) = AiCliOverride.Resolve("Claude", [], Env("/opt/fake/claude"));

        Assert.Equal("/opt/fake/claude", command);
    }

    [Fact]
    public void Resolve_TreatsNullArgsAsEmpty()
    {
        var (command, args) = AiCliOverride.Resolve("claude", null, Env(null));

        Assert.Equal("claude", command);
        Assert.Empty(args);
    }
}
