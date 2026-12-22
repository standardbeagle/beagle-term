using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

public class KeyConfigHandlerTests
{
    [Fact]
    public void Parse_ReadsTheLeader_AndBindingsAtTheTopAndInAGroup()
    {
        var config = KeyConfigHandler.Parse("""
            // mine
            leader "ctrl+b"
            bind "j" "desktop:next"
            group "pane" {
                bind "s" "pane:split"
            }
            bind ";" "app:settings"
            """, "keys.kdl");

        Assert.Equal("ctrl+b", config.Leader);
        Assert.Empty(config.Problems);
        Assert.Equal(
            [("j", "desktop:next", null), ("s", "pane:split", "pane"), (";", "app:settings", (string?)null)],
            config.Binds.Select(b => (b.Key, b.Id, b.In)));
    }

    [Theory]
    [InlineData("bind \"j\"", "takes a key and a command")]
    [InlineData("colour \"red\"", "is not understood")]
    [InlineData("bind \"j\" \"a\"\n}\nbind \"k\" \"b\"", "the rest of the file")]
    [InlineData("leader \"ctrl", "not closed")]
    public void Parse_SaysWhatItCouldNotRead(string text, string expected)
    {
        var config = KeyConfigHandler.Parse(text, "keys.kdl");

        Assert.Contains(config.Problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Load_AMissingFile_IsNoBindingsAndNoProblem()
    {
        var config = KeyConfigHandler.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "keys.kdl"));

        Assert.Null(config.Leader);
        Assert.Empty(config.Binds);
        Assert.Empty(config.Problems);
    }
}
