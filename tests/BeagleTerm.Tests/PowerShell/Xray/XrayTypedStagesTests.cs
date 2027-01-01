using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Xray;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>
/// A bash line's stages are named as typed, and only when it has exactly the stages that ran. Pure: the real
/// translation and the real plan, with nothing run.
/// </summary>
public class XrayTypedStagesTests
{
    /// <summary>The stage texts of the report <paramref name="typed"/> would get.</summary>
    private static string[] NamesFor(string typed)
    {
        var ran = PowerShellHost.TranspileBashStatic(typed);
        Assert.NotNull(ran);
        var plan = PipelineXrayPlan.TryCreate(ran!, _ => true);
        Assert.NotNull(plan);
        var report = new XrayRecorder(plan!.StageTexts.Count, _ => null).Build(plan.StageTexts, plan.Captured);
        return report.NamedAsTyped(typed).Stages.Select(s => s.Text).ToArray();
    }

    [Theory]
    [InlineData("ls -la | grep log", new[] { "ls -la", "grep log" })]
    [InlineData("ls -la | grep log | Select-Object -First 3", new[] { "ls -la", "grep log", "Select-Object -First 3" })]
    [InlineData("echo 'a|b' | grep \"a|b\" | head -1", new[] { "echo 'a|b'", "grep \"a|b\"", "head -1" })]
    [InlineData("  ls -la|grep log  # the logs", new[] { "ls -la", "grep log" })]
    public void A_bash_line_is_named_as_typed(string typed, string[] names)
    {
        Assert.Equal(names, NamesFor(typed));
    }

    [Fact]
    public void A_line_that_ran_as_more_stages_keeps_the_names_of_what_ran()
    {
        // Select-String reads text, so the translation puts a stage of its own in front of it.
        var names = NamesFor("ls -la | Select-String log");

        Assert.Equal(3, names.Length);
        Assert.StartsWith("Invoke-BashLs", names[0]);
    }

    [Theory]
    [InlineData("echo $(ls | head -1) | grep a", new[] { "echo $(ls | head -1)", "grep a" })]
    [InlineData("ls missing |& grep a\\|b", new[] { "ls missing", "grep a\\|b" })]
    [InlineData("ls |\n  grep log", new[] { "ls", "grep log" })]
    [InlineData("ls 2>/dev/null | grep log > out.txt", new[] { "ls 2>/dev/null", "grep log > out.txt" })]
    public void Only_a_pipe_between_two_commands_separates_stages(string line, string[] stages)
    {
        Assert.Equal(stages, XrayTypedStages.Split(line));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ls -la")]                       // one command
    [InlineData("ls | grep a; ls | grep b")]     // two pipelines
    [InlineData("ls | grep a && echo yes")]      // a chain
    [InlineData("ls | grep a &")]                // a background job
    [InlineData("! ls | grep a")]                // not the stages alone
    [InlineData("(ls | head -1) | grep a")]      // a stage with a pipeline of its own
    [InlineData("cat <<E | grep a\na|b\nE")]     // a here-document
    [InlineData("ls | grep 'a")]                 // does not parse
    public void Anything_but_one_plain_pipeline_is_not_split(string line)
    {
        Assert.Null(XrayTypedStages.Split(line));
    }
}
