using BeagleTerm.SessionServer.Enhanced;
using Xunit;

namespace BeagleTerm.Tests.Enhanced;

/// <summary>Reading the user's stored rules: what is wrong is left out and named, and never takes the rest with it.</summary>
public sealed class EnhancedRulesTests
{
    private static readonly string[] BuiltIns = ["git-status", "git-log", "git-blame", "git-conflicts", "git-rebase"];

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("""{"version":1}""")]
    public void NothingChanged_IsTheBuiltInRules(string? stored)
    {
        var rules = EnhancedRules.Read(stored);
        Assert.Equal(BuiltIns, rules.Rules.Select(r => r.Id));
        Assert.True(rules.Readable);
        Assert.Empty(rules.Problems);
        Assert.Equal(EnhancedChoice.Enhanced, rules.Enter);
    }

    [Theory]
    [InlineData("{", "could not be read")]
    [InlineData("[]", "could not be read")]
    [InlineData("{}", "could not be read")]
    [InlineData("""{"version":"1"}""", "could not be read")]
    [InlineData("""{"version":2,"enter":"standard"}""", "newer version")]
    public void TextThatCannotBeUsed_LeavesTheBuiltInRules_AndSaysSo(string stored, string says)
    {
        var rules = EnhancedRules.Read(stored);
        Assert.False(rules.Readable);
        Assert.Equal(BuiltIns, rules.Rules.Select(r => r.Id));
        Assert.Equal(EnhancedChoice.Enhanced, rules.Enter);
        Assert.Contains(says, Assert.Single(rules.Problems).Message);
    }

    [Fact]
    public void TextTooLarge_IsNotRead() => Assert.False(EnhancedRules.Read(new string(' ', EnhancedRules.MaxChars) + "{}").Readable);

    [Theory]
    [InlineData("""{"match":"a","run":"b"}""", "#1", "no id")]
    [InlineData("""7""", "#1", "not a rule")]
    [InlineData("""{"id":"x","run":"b"}""", "x", "needs a command to match")]
    [InlineData("""{"id":"x","match":"a"}""", "x", "must do one thing")]
    [InlineData("""{"id":"x","match":"a","run":"b","standard":true}""", "x", "must do one thing")]
    [InlineData("""{"id":"x","match":"a","view":"nope"}""", "x", "no view named")]
    [InlineData("""{"id":"x","match":"a","run":"b","choice":"maybe"}""", "x", "choice must be")]
    [InlineData("""{"id":"x","match":"a *","run":"b"}""", "x", "{args}")]
    [InlineData("""{"id":"x","match":"a","run":"b {args}"}""", "x", "nothing to stand for")]
    [InlineData("""{"id":"x","match":"a *","run":"b '{args}'"}""", "x", "must stand by itself")]
    [InlineData("""{"id":"x","match":"a *","run":"b --f={args}"}""", "x", "must stand by itself")]
    [InlineData("""{"id":"x","match":"a","run":"b\nc"}""", "x", "one line")]
    [InlineData("""{"id":"git-log","match":"a","run":"b"}""", "git-log", "already has this id")]
    public void ABadRule_IsLeftOut_AndNamed(string rule, string name, string says)
    {
        var rules = EnhancedRules.Read($$"""{"version":1,"rules":[{{rule}},{"id":"good","match":"ok","run":"fine"}]}""");
        var problem = Assert.Single(rules.Problems);
        Assert.Equal(name, problem.Rule);
        Assert.Contains(says, problem.Message);
        Assert.Equal([.. BuiltIns, "good"], rules.Rules.Select(r => r.Id));
        Assert.True(rules.Readable);
    }

    [Fact]
    public void BadChoices_AreNamed_AndTheGoodOnesHold()
    {
        var rules = EnhancedRules.Read("""{"version":1,"enter":"off","choices":{"git-status":"off","git-log":"x","gone":"off"}}""");
        Assert.Equal([null, "git-log", "gone"], rules.Problems.Select(p => p.Rule).Order());
        Assert.Equal(EnhancedChoice.Off, rules.Effective(rules.Rules[0]));
        Assert.Equal(EnhancedChoice.Enhanced, rules.Effective(rules.Rules[1]));
    }

    [Fact]
    public void TooManyRules_KeepsTheFirst_AndSaysSo()
    {
        var many = string.Join(',', Enumerable.Range(0, EnhancedRules.MaxRules + 5).Select(i => $$"""{"id":"r{{i}}","match":"c{{i}}","run":"b"}"""));
        var rules = EnhancedRules.Read($$"""{"version":1,"rules":[{{many}}]}""");
        Assert.Equal(BuiltIns.Length + EnhancedRules.MaxRules, rules.Rules.Count);
        Assert.Contains("first 200", Assert.Single(rules.Problems).Message);
    }
}
