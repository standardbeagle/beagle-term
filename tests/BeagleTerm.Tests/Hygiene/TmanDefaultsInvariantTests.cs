using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// The repo's <c>.tman.kdl</c> <c>defaults</c> never set <c>max-cpu</c>. It is meant as a kernel quota, but where
/// tman cannot set one (nested inside fleet-run's scope) it kills the run's process tree once CPU stays above the
/// limit, so every build that filled a small runner died as <c>cpu 98% &gt; max-cpu 98% sustained</c>, exit 126
/// (2026-12-21: at least 12 fleet-run runs). Fleet admission and the per-booking compiler cap bound CPU instead;
/// a busy run is not a broken one.
/// </summary>
public class TmanDefaultsInvariantTests
{
    private static readonly Regex DefaultsBlock = new(@"^defaults\s*\{(?<body>[^}]*)\}", RegexOptions.Multiline);
    private static readonly Regex MaxCpu = new(@"^\s*max-cpu\b", RegexOptions.Multiline);

    [Fact]
    public void Defaults_NeverSetMaxCpu()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), ".tman.kdl")).Replace("\r\n", "\n");
        var why = WhyNot(text);
        Assert.True(why is null, why);
    }

    [Theory]
    [InlineData("defaults {\n    max-time \"20m\"\n    max-mem 8192\n}\n", true)]
    [InlineData("defaults {\n    max-mem 8192\n    max-cpu 98\n}\n", false)]
    [InlineData("defaults {\n    // max-cpu 98 would cull a busy build\n    max-mem 8192\n}\n", true)]
    [InlineData("alias \"x\" {\n    max-cpu 50\n}\ndefaults {\n    max-mem 8192\n}\n", true)]
    public void TheRule_ReadsTheDefaultsBlockAsMeant(string kdl, bool clean) =>
        Assert.Equal(clean, WhyNot(kdl) is null);

    private static string? WhyNot(string kdl)
    {
        var m = DefaultsBlock.Match(kdl);
        if (!m.Success) return ".tman.kdl has no top-level defaults block; the rule no longer reads it";
        var body = Regex.Replace(m.Groups["body"].Value, @"//[^\n]*", "");
        return MaxCpu.IsMatch(body)
            ? ".tman.kdl defaults set max-cpu: where tman cannot set a kernel quota it kills the run's tree when it is busy. " +
              "Leave CPU to fleet admission and the compiler cap."
            : null;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
