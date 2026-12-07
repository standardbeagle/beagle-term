using System.Management.Automation;
using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>The live objects behind result rows, for $sel and edits: bounded per command and in all.</summary>
public class ResultObjectIndexTests
{
    [Fact]
    public void Rows_resolve_in_the_order_asked_and_missing_ones_are_named()
    {
        var index = new ResultObjectIndex();
        index.BeginCommand();
        var a = new PSObject("a");
        var b = new PSObject("b");
        index.Add("ra", a);
        index.Add("rb", b);

        var (found, missing) = index.Resolve(["rb", "nope", "ra"]);

        Assert.Same(b, found[0]);
        Assert.Same(a, found[1]);
        Assert.Equal(["nope"], missing);
    }

    [Fact]
    public void A_command_holds_at_most_its_cap()
    {
        var index = new ResultObjectIndex(perCommand: 2, commands: 2);
        index.BeginCommand();
        for (var i = 0; i < 5; i++) index.Add($"r{i}", new PSObject(i));

        Assert.Equal(2, index.Count);
        Assert.False(index.TryGet("r2", out _));
    }

    [Fact]
    public void Old_commands_age_out_and_an_empty_command_does_not_push_one_out()
    {
        var index = new ResultObjectIndex(perCommand: 10, commands: 2);
        index.BeginCommand(); index.Add("first", new PSObject(1));
        index.BeginCommand(); index.Add("second", new PSObject(2));
        index.BeginCommand(); // no rows
        index.BeginCommand(); // none again
        Assert.True(index.TryGet("first", out _));
        Assert.True(index.TryGet("second", out _));

        index.Add("third", new PSObject(3));
        Assert.False(index.TryGet("first", out _));
        Assert.True(index.TryGet("second", out _));
        Assert.True(index.TryGet("third", out _));
    }
}
