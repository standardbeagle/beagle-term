using BeagleTerm.PowerShell.Xray;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>
/// Which lines the X-ray rewrites, and exactly how: a tap BETWEEN stages only, never after the last one, and never
/// beside a command that is not PowerShell. Pure (the parser only; command kinds come from a fake resolver).
/// </summary>
public class PipelineXrayPlanTests
{
    private static readonly HashSet<string> Native = new(StringComparer.OrdinalIgnoreCase) { "git", "grep", "sort.exe" };

    private static bool IsPs(string name) => !Native.Contains(name);

    [Fact]
    public void A_multi_stage_pipeline_gets_a_tap_between_every_stage_and_none_after_the_last()
    {
        var plan = PipelineXrayPlan.TryCreate("Get-Process | Where CPU -gt 10 | Sort WS | Select -First 5", IsPs);

        Assert.NotNull(plan);
        Assert.Equal(
            "Get-Process | Invoke-BeagleXrayTap 0 | Where CPU -gt 10 | Invoke-BeagleXrayTap 1 | Sort WS | Invoke-BeagleXrayTap 2 | Select -First 5",
            plan!.Instrumented);
        Assert.Equal(["Get-Process", "Where CPU -gt 10", "Sort WS", "Select -First 5"], plan.StageTexts);
        Assert.All(plan.Captured, c => Assert.True(c));
    }

    [Theory]
    [InlineData("Get-Process")]                         // one stage: nothing to X-ray
    [InlineData("Get-Process | Sort; Get-Date | Out-String")] // two pipelines
    [InlineData("Get-Item x | Out-Null && Get-Date | Out-String")] // a chain
    [InlineData("Get-Process | Sort WS &")]             // a background job
    [InlineData("Get-Process | Where {")]               // does not parse
    [InlineData("param($x) Get-Process | Sort")]        // a script, not a line
    [InlineData("")]
    public void Anything_but_one_plain_pipeline_runs_untouched(string line)
    {
        Assert.Null(PipelineXrayPlan.TryCreate(line, IsPs));
    }

    [Fact]
    public void The_exit_code_capture_suffix_and_the_signal_poll_trailer_do_not_stop_it()
    {
        var line = "Get-ChildItem | Sort Length\n$global:__BeagleLastExit = [pscustomobject]@{ Ok = [bool]$?; Code = $LASTEXITCODE }"
            + "; if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }";

        var plan = PipelineXrayPlan.TryCreate(line, IsPs);

        Assert.NotNull(plan);
        Assert.StartsWith("Get-ChildItem | Invoke-BeagleXrayTap 0 | Sort Length\n$global:__BeagleLastExit", plan!.Instrumented);
        Assert.Equal(2, plan.StageTexts.Count);
    }

    [Fact]
    public void A_boundary_beside_a_native_program_is_never_tapped()
    {
        // git → Select-String: a native's output; Select-String → Sort: both PowerShell.
        var plan = PipelineXrayPlan.TryCreate("git log --oneline | Select-String fix | Sort-Object", IsPs);

        Assert.NotNull(plan);
        Assert.Equal("git log --oneline | Select-String fix | Invoke-BeagleXrayTap 1 | Sort-Object", plan!.Instrumented);
        Assert.Equal([false, true, true], plan.Captured);
    }

    [Fact]
    public void Native_to_native_is_left_as_a_byte_pipe()
    {
        Assert.Null(PipelineXrayPlan.TryCreate("git log | grep fix", IsPs));
    }

    [Fact]
    public void A_command_named_by_an_expression_may_be_native_and_is_not_tapped()
    {
        Assert.Null(PipelineXrayPlan.TryCreate("& $tool --list | Sort-Object", IsPs));
        Assert.Null(PipelineXrayPlan.TryCreate("& (Resolve-BashCommand 'ls') | Sort-Object", IsPs));
    }

    [Fact]
    public void An_expression_first_stage_is_tapped()
    {
        var plan = PipelineXrayPlan.TryCreate("1..10 | Where-Object { $_ % 2 } | ForEach-Object { $_ * 3 }", IsPs);

        Assert.NotNull(plan);
        Assert.Equal("1..10 | Invoke-BeagleXrayTap 0 | Where-Object { $_ % 2 } | Invoke-BeagleXrayTap 1 | ForEach-Object { $_ * 3 }",
            plan!.Instrumented);
    }

    [Fact]
    public void A_transpiled_bash_line_keeps_its_objects_and_is_tapped()
    {
        // What `ls /tmp | head -3` becomes once KeepObjectsForObjectCmdlets has run: ps-bash functions throughout.
        var plan = PipelineXrayPlan.TryCreate("Invoke-BashLs /tmp | Invoke-BashHead -n 3", IsPs);

        Assert.NotNull(plan);
        Assert.Equal("Invoke-BashLs /tmp | Invoke-BeagleXrayTap 0 | Invoke-BashHead -n 3", plan!.Instrumented);
    }

    [Fact]
    public void Redirections_stay_with_their_stage()
    {
        var plan = PipelineXrayPlan.TryCreate("Get-Item a,b 2>&1 | Select-Object Name", IsPs);

        Assert.NotNull(plan);
        Assert.Equal("Get-Item a,b 2>&1 | Invoke-BeagleXrayTap 0 | Select-Object Name", plan!.Instrumented);
    }

    [Fact]
    public void A_resolver_that_throws_counts_as_native()
    {
        Assert.Null(PipelineXrayPlan.TryCreate("Get-Process | Sort", _ => throw new InvalidOperationException()));
    }
}
