using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Assist;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Assist;

/// <summary>
/// Explain reads a line with PowerShell's parser and static binder and the session's help, and runs none of it.
/// Integration category (<c>tman testf "FullyQualifiedName~.Assist."</c>).
/// </summary>
[Trait("Category", "Integration")]
[Collection("PsRunspaceSerial")]
public class CommandExplainerRunspaceTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public CommandExplainerRunspaceTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    private const string Function = """
        function global:Invoke-ExplainProbe {
            <#
            .SYNOPSIS
            Probes explain.
            .PARAMETER Name
            Who to greet.
            #>
            param(
                [Parameter(Position = 0)][string]$Name,
                [int]$Count = 1,
                [switch]$Loud,
                [Parameter(ValueFromPipeline)][object]$InputObject
            )
            process { $global:ExplainProbeRan = $true; "$Name x$Count" }
        }
        """;

    private async Task DefineAsync(string script) =>
        await _host.ExecuteAsync(script, _ => { }, _ => { }, _ => { }, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    private CommandExplanation Explain(string line)
    {
        var previous = Runspace.DefaultRunspace;
        Runspace.DefaultRunspace = _host.GetRunspace();
        try { return CommandExplainer.Explain(line, new CommandHelpReader(_host.GetRunspace()) { Budget = TestTimeouts.Hang }); }
        finally { Runspace.DefaultRunspace = previous; }
    }

    [Fact]
    public async Task Each_argument_names_the_parameter_it_binds_to_and_its_help()
    {
        await DefineAsync(Function + "\n$global:ExplainProbeRan = $false");
        var result = Explain("Invoke-ExplainProbe world -Count 3 -Loud");

        var stage = Assert.Single(result.Stages);
        Assert.Equal("Invoke-ExplainProbe", stage.Command);
        Assert.Equal("Probes explain.", stage.Synopsis);
        Assert.Null(stage.PipelineInput);
        var name = stage.Arguments.Single(a => a.Parameter == "Name");
        Assert.Equal("world", name.Text);
        Assert.True(name.Positional);
        Assert.Equal("Who to greet.", name.Description);
        var count = stage.Arguments.Single(a => a.Parameter == "Count");
        Assert.Equal("3", count.Text);
        Assert.False(count.Positional);
        Assert.Contains(stage.Arguments, a => a.Parameter == "Loud");

        // Explain never runs the line.
        var output = new List<string?>();
        await _host.ExecuteAsync("if ($global:ExplainProbeRan) { 'RAN' } else { 'NOT-RUN' }", b => output.Add(b.Content), o => output.Add(o.DisplayName), _ => { }, CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        var text = string.Join("\n", output);
        Assert.Contains("NOT-RUN", text);
        Assert.DoesNotContain("RAN\n", text + "\n");
    }

    [Fact]
    public async Task A_pipeline_explains_every_stage_and_what_the_pipe_binds_to()
    {
        await DefineAsync(Function);
        var result = Explain("1..3 | Invoke-ExplainProbe -Name x | Out-Null");

        Assert.Equal(3, result.Stages.Count);
        Assert.Null(result.Stages[0].Command); // an expression stage
        Assert.Contains("-InputObject", result.Stages[1].PipelineInput);
        Assert.Equal("Out-Null", result.Stages[2].Command);
    }

    [Fact]
    public async Task An_alias_says_what_it_resolved_to()
    {
        await DefineAsync("Set-Alias -Name xprobe -Value Invoke-ExplainProbe -Scope Global\n" + Function);
        var stage = Assert.Single(Explain("xprobe -Count 2").Stages);

        Assert.Equal("Invoke-ExplainProbe", stage.Command);
        Assert.Equal("xprobe", stage.AliasOf);
    }

    [Fact]
    public void A_line_that_does_not_parse_reports_where_and_explains_what_it_can()
    {
        var result = Explain("Get-ChildItem -Path (");
        Assert.NotEmpty(result.Errors);
        Assert.Matches(@"^\d+:\d+: ", result.Errors[0]);
    }

    [Fact]
    public void An_empty_or_oversized_line_explains_nothing()
    {
        Assert.Empty(Explain("   ").Stages);
        Assert.Empty(Explain(new string('a', CommandExplainer.MaxLineChars + 1)).Stages);
    }
}
