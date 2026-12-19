using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer.SmartCd;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>Which completion requests get the smart cd's frecency matches, and how they are merged with the native ones.</summary>
public class SmartCdCompletionTests
{
    [Theory]
    [InlineData("cd ag", 5, "ag", 3)]
    [InlineData("cd ", 3, "", 3)]
    [InlineData("z ag", 4, "ag", 2)]
    [InlineData("cd -i ag", 8, "ag", 6)]
    public void Completion_ForTheFirstArgument(string input, int cursor, string word, int start)
    {
        var request = SmartCdCompletions.Parse(input, cursor);
        Assert.NotNull(request);
        Assert.Equal(word, request.Value.Word);
        Assert.Equal(start, request.Value.Start);
    }

    [Theory]
    [InlineData("cd", 2)]           // still the command
    [InlineData("ls ag", 5)]
    [InlineData("cd ./sr", 7)]      // a path is the native completion's
    [InlineData("cd ~/w", 6)]
    [InlineData("cd a b", 6)]       // a second argument
    [InlineData("cd x | ls ag", 12)]
    [InlineData("cd -", 4)]
    public void Completion_NotForAnythingElse(string input, int cursor) =>
        Assert.Null(SmartCdCompletions.Parse(input, cursor));

    [Fact]
    public void Merge_PutsFrecencyFirst_AndDropsTheSameDirectoryFromNative()
    {
        var request = SmartCdCompletions.Parse("cd ag", 5)!.Value;
        List<TabCompletionItem> frecency = [Item("/w/agnt", SmartCdCompletions.Kind)];
        var native = new TabCompletionResult
        {
            ReplacementIndex = 3, ReplacementLength = 2,
            Completions = [Item("/w/agnt/", null), Item("./agenda", null)],
        };
        var merged = SmartCdCompletions.Merge(request, frecency, native)!;
        Assert.Equal(["/w/agnt", "./agenda"], merged.Completions.Select(c => c.CompletionText));
        Assert.Equal(SmartCdCompletions.Kind, merged.Completions[0].CompletionKind);
    }

    [Fact]
    public void Merge_WithNoNativeAnswer_ReplacesTheWord()
    {
        var request = SmartCdCompletions.Parse("cd ag", 5)!.Value;
        var merged = SmartCdCompletions.Merge(request, [Item("/w/agnt", SmartCdCompletions.Kind)], null)!;
        Assert.Equal((3, 2), (merged.ReplacementIndex, merged.ReplacementLength));
    }

    [Fact]
    public void Quote_OnlyWhenNeeded()
    {
        Assert.Equal("/w/agnt", SmartCdCompletions.Quote("/w/agnt"));
        Assert.Equal("'/w/my proj'", SmartCdCompletions.Quote("/w/my proj"));
    }

    private static TabCompletionItem Item(string text, string? kind) => new()
    {
        CompletionText = text, ListItemText = text, ResultType = "providerContainer", CompletionKind = kind,
    };
}
