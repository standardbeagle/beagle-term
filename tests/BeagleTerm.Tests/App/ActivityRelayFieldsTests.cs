using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI relays a daemon's process.listActivity rows field by field. A field the clients read that the relay drops is
/// silently absent: the name went through without its source, so the phone read the daemon's name as an old daemon's
/// spawn name and named the terminal itself (docs/design/terminal-names.md).
/// </summary>
public sealed class ActivityRelayFieldsTests
{
    [Theory]
    [InlineData("name")]
    [InlineData("nameSource")]
    [InlineData("commandLine")]
    [InlineData("spawnName")]
    [InlineData("turnStartedAt")]
    [InlineData("stateSince")]
    [InlineData("project")]
    [InlineData("folder")]
    [InlineData("mail")]
    [InlineData("attention")]
    [InlineData("service")]
    [InlineData("prompt")]
    public void TheListingRelay_CarriesWhatTheCardsAreNamedFrom(string field) =>
        Assert.Contains(field, ProcessHandler.ActivityRowFields);

    /// <summary>What answering a paused agent costs has a list of its own (<c>process:promptCaches</c>), which also has the chats: the rows do not carry it twice.</summary>
    [Fact]
    public void TheListingRelay_LeavesThePromptCacheToItsOwnList() => Assert.DoesNotContain("promptCache", ProcessHandler.ActivityRowFields);
}
