using System.Collections.Concurrent;
using System.Management.Automation;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Xray;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>
/// The X-ray on a real runspace: the tapped pipeline produces exactly what the untapped one does, runs once, stops
/// early when a stage stops it, and reports per-stage counts and what a filter dropped. Runspace-heavy, so in the
/// Integration category (<c>tman test</c>, or <c>tman testf "FullyQualifiedName~Xray"</c>).
/// </summary>
[Trait("Category", "Integration")]
[Collection("PsRunspaceSerial")]
public class PipelineXrayRunspaceTests : IClassFixture<SharedPowerShellHostFixture>, IDisposable
{
    private readonly PowerShellHost _host;
    private readonly string _dir;
    private readonly TestTempDir _dirTmp = TestTempDir.Create("xray");

    public PipelineXrayRunspaceTests(SharedPowerShellHostFixture fixture)
    {
        _host = fixture.Host;
        _dir = _dirTmp.Path;
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "1234567890");
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "12");
        File.WriteAllText(Path.Combine(_dir, "c.txt"), "1234567890123");
    }

    public void Dispose()
    {
        _dirTmp.Dispose();
    }

    private async Task<(List<ObjectData> Objects, List<OutputBlock> Text, List<string> Errors, XrayReport? Report)> Run(string command, bool xray = true)
    {
        var objects = new List<ObjectData>();
        var text = new List<OutputBlock>();
        var errors = new List<string>();
        XrayReport? report = null;
        await _host.ExecuteAsync(command, text.Add, objects.Add, errors.Add, CancellationToken.None,
            xray ? r => report = r : null).WaitAsync(TimeSpan.FromMinutes(2));
        return (objects, text, errors, report);
    }

    private string Quoted => ObjectEditMap.Quote(_dir);

    [Fact]
    public async Task The_same_object_twice_is_dropped_twice()
    {
        var (objects, _, errors, report) = await Run("@([pscustomobject]@{ N = 1 }) * 2 | Where-Object N -gt 5");

        Assert.Empty(errors);
        Assert.Empty(objects);
        var source = report!.Stages[0];
        Assert.Equal(2, source.Count);
        Assert.Equal(2, source.Dropped);
        Assert.Equal(source.Samples.Select(s => s.Id), source.DroppedSampleIds);
    }

    [Fact]
    public async Task The_same_object_held_back_when_the_pipeline_is_cut_short_is_no_drop()
    {
        var (objects, _, errors, report) = await Run(
            "@([pscustomobject]@{ N = 1 }) * 3 | Select-Object -SkipLast 1 | Select-Object -First 2");

        Assert.Empty(errors);
        Assert.Equal(2, objects.Count);
        Assert.Equal("stopped", report!.Stages[0].NextStage);
        Assert.Equal(0, report.Stages[0].Dropped);
    }

    [Fact]
    public async Task A_filter_stage_reports_its_counts_and_what_it_dropped()
    {
        var (objects, _, errors, report) = await Run($"Get-ChildItem -LiteralPath {Quoted} | Where-Object Length -gt 5 | Sort-Object Name");

        Assert.Empty(errors);
        Assert.Equal(2, objects.Count);
        Assert.NotNull(report);
        Assert.Equal(3, report!.Stages.Count);
        var (source, filter, sort) = (report.Stages[0], report.Stages[1], report.Stages[2]);
        Assert.Equal(3, source.Count);
        Assert.Equal("filtered", source.NextStage);
        Assert.Equal(1, source.Dropped);
        Assert.Single(source.DroppedSampleIds);
        Assert.Contains("Length", source.Properties);
        Assert.Equal("System.IO.FileInfo", source.Types[0].Name);
        Assert.Equal(2, filter.Count);
        Assert.Equal("passed", filter.NextStage);
        Assert.Equal("final", sort.NextStage);
        // The last stage's samples ARE the rows the client was sent.
        Assert.Equal(objects.Select(o => o.Id), sort.Samples.Select(s => s.Id));
    }

    [Fact]
    public async Task A_filter_over_custom_objects_reports_which_samples_it_dropped()
    {
        var (objects, _, errors, report) = await Run(
            "1..12 | ForEach-Object { [pscustomobject]@{ Job = \"build-$_\"; Minutes = $_ * 3 } } | Where-Object Minutes -ge 24");

        Assert.Empty(errors);
        Assert.Equal(5, objects.Count);
        Assert.NotNull(report);
        var made = report!.Stages[1];
        Assert.Equal(12, made.Count);
        Assert.Equal("filtered", made.NextStage);
        Assert.Equal(7, made.Dropped);
        // The struck-through rows are the first seven samples (Minutes 3..21), named by the samples' own ids.
        Assert.Equal(made.Samples.Take(7).Select(s => s.Id), made.DroppedSampleIds);
    }

    [Fact]
    public async Task The_tapped_pipeline_emits_exactly_what_the_untapped_one_does()
    {
        var line = $"Get-ChildItem -LiteralPath {Quoted} | Sort-Object Length -Descending | Select-Object -First 2 Name, Length";
        var plain = await Run(line, xray: false);
        var tapped = await Run(line);

        Assert.Null(plain.Report);
        Assert.NotNull(tapped.Report);
        Assert.Equal(plain.Objects.Select(o => o.DisplayName), tapped.Objects.Select(o => o.DisplayName));
        Assert.Equal("transformed", tapped.Report!.Stages[1].NextStage);
    }

    [Fact]
    public async Task A_collection_sent_as_one_object_is_not_unrolled_by_the_tap()
    {
        var (_, text, _, report) = await Run("Write-Output -NoEnumerate @(1,2,3) | ForEach-Object { $_.Count } | Out-String");

        Assert.NotNull(report);
        Assert.Equal("3", string.Concat(text.Select(t => t.Content)).Trim());
        Assert.Equal(1, report!.Stages[0].Count);
    }

    [Fact]
    public async Task Side_effects_happen_once()
    {
        await Run("$global:xrayHits = 0; 1..3 | ForEach-Object { $global:xrayHits++; $_ } | Measure-Object | Out-Null");
        Assert.Equal(3, Convert.ToInt32(_host.GetVariable("xrayHits") is System.Management.Automation.PSObject p ? p.BaseObject : _host.GetVariable("xrayHits")));
    }

    [Fact]
    public async Task A_stage_that_stops_early_still_stops_its_upstream()
    {
        var (_, _, errors, report) = await Run("1..10000000 | Select-Object -First 2 | Out-String");

        Assert.Empty(errors);
        Assert.NotNull(report);
        Assert.True(report!.Stages[0].Count < 1000, $"the source ran on: {report.Stages[0].Count}");
    }

    [Fact]
    public async Task Select_First_stopping_the_pipeline_is_reported_as_a_stop_not_a_drop_by_the_stage_before()
    {
        var (objects, _, errors, report) = await Run($"Get-ChildItem -LiteralPath {Quoted} | Sort-Object Length | Select-Object -First 2");

        Assert.Empty(errors);
        Assert.Equal(2, objects.Count);
        Assert.NotNull(report);
        var (source, sort, select) = (report!.Stages[0], report.Stages[1], report.Stages[2]);
        // Sort read everything; the stop cut off the one it had not emitted yet. Never "Sort dropped one".
        Assert.Equal("stopped", source.NextStage);
        Assert.Null(source.Dropped);
        Assert.Empty(source.DroppedSampleIds);
        Assert.Null(source.StoppedBy);
        Assert.Equal("stopped", sort.NextStage);
        Assert.Equal(0, sort.Dropped);
        Assert.Empty(sort.DroppedSampleIds);
        Assert.Equal(2, sort.StoppedBy);
        Assert.Equal(2, select.Count);
    }

    [Fact]
    public async Task A_stop_names_the_stopper_on_every_stage_it_cut_short()
    {
        var (_, _, errors, report) = await Run("1..10000000 | ForEach-Object { [pscustomobject]@{ N = $_ } } | Select-Object -First 2 | Out-String");

        Assert.Empty(errors);
        Assert.NotNull(report);
        Assert.Equal(2, report!.Stages[0].StoppedBy);
        Assert.Equal(2, report.Stages[1].StoppedBy);
        Assert.Equal("stopped", report.Stages[1].NextStage);
        Assert.Null(report.Stages[2].StoppedBy); // the stopper itself runs to its end
    }

    [Fact]
    public async Task A_filter_before_a_stop_still_reports_what_it_really_dropped()
    {
        var (_, _, errors, report) = await Run("1..100 | Where-Object { $_ % 2 } | Select-Object -First 2");

        Assert.Empty(errors);
        Assert.Equal(2, report!.Stages[2].Count); // numbers render as text, so count the stage, not the rows
        var (source, where) = (report!.Stages[0], report.Stages[1]);
        Assert.Equal("filtered", source.NextStage);
        Assert.Equal(1, source.Dropped); // the 2, dropped by Where before Select stopped on the 3
        Assert.Equal(2, source.StoppedBy);
        Assert.Equal("stopped", where.NextStage);
        Assert.Equal(0, where.Dropped);
    }

    [Fact]
    public async Task A_pipeline_that_ran_to_its_end_names_no_stopper()
    {
        var (_, _, errors, report) = await Run($"Get-ChildItem -LiteralPath {Quoted} | Where-Object Length -gt 5 | Sort-Object Name");

        Assert.Empty(errors);
        Assert.All(report!.Stages, s => Assert.Null(s.StoppedBy));
    }

    /// <summary>A stage that breaks off the whole command cuts the stages after it short too: it is named, never the next one.</summary>
    [Theory]
    [InlineData("throw 'broken'", 1)]
    [InlineData("Write-Error 'broken' -ErrorAction Stop", 1)]
    [InlineData("break", 1)]
    [InlineData("throw [System.Management.Automation.PipelineStoppedException]::new()", 1)]
    public async Task A_stage_that_ends_the_command_is_not_blamed_on_the_next_one(string end, int stoppedBy)
    {
        XrayReport? report = null;
        await Record.ExceptionAsync(() => _host.ExecuteAsync(
            $"Get-ChildItem -LiteralPath {Quoted} | ForEach-Object {{ {end} }} | Sort-Object Name",
            _ => { }, _ => { }, _ => { }, CancellationToken.None, r => report = r).WaitAsync(TestTimeouts.Hang));

        Assert.NotNull(report);
        Assert.Equal(3, report!.Stages.Count);
        Assert.Equal(1, report.Stages[0].Count);
        Assert.Equal([(int?)stoppedBy, null, null], report.Stages.Select(s => s.StoppedBy));
        // Nor is the object the stage ended on one it dropped.
        Assert.Equal(("stopped", (long?)null), (report.Stages[0].NextStage, report.Stages[0].Dropped));
    }

    /// <summary>A cmdlet's own error ends the pipeline without failing the command, here once its input is over.</summary>
    [Fact]
    public async Task A_cmdlet_that_fails_is_not_blamed_on_the_next_one()
    {
        var (_, _, errors, report) = await Run("'{bad' | ConvertFrom-Json | Sort-Object");

        Assert.NotEmpty(errors);
        Assert.Equal(3, report!.Stages.Count);
        Assert.All(report.Stages, s => Assert.Null(s.StoppedBy));
    }

    /// <summary>What a later statement does says nothing of the pipeline before it.</summary>
    [Fact]
    public async Task An_error_after_the_pipeline_leaves_the_stopper_named()
    {
        XrayReport? report = null;
        await Record.ExceptionAsync(() => _host.ExecuteAsync("1..100 | Select-Object -First 3; $x = $(throw 'late')",
            _ => { }, _ => { }, _ => { }, CancellationToken.None, r => report = r).WaitAsync(TestTimeouts.Hang));

        Assert.NotNull(report);
        Assert.Equal(1, report!.Stages[0].StoppedBy);
    }

    /// <summary>The pipeline was over, stopped by its own -First, when the cancel came: that changes nothing about who stopped it.</summary>
    [Fact]
    public async Task A_cancel_after_the_pipeline_ended_leaves_the_stopper_named()
    {
        using var cancel = new CancellationTokenSource();
        XrayReport? report = null;
        // Two format records and one row: a table without widths is held back until the pipeline has ended.
        await Record.ExceptionAsync(() => _host.ExecuteAsync(
            "1..100 | ForEach-Object { [pscustomobject]@{ N = $_ } } | Format-Table | Select-Object -First 3",
            _ => cancel.Cancel(), _ => { }, _ => { }, cancel.Token, r => report = r).WaitAsync(TestTimeouts.Hang));

        Assert.True(cancel.IsCancellationRequested);
        Assert.NotNull(report);
        Assert.Equal(3, report!.Stages[2].StoppedBy);
    }

    /// <summary>Two stages stop early, each on its own: every stage cut short names the one that stopped IT.</summary>
    [Fact]
    public async Task Of_two_stoppers_each_stage_names_its_own()
    {
        var (_, _, errors, report) = await Run(
            "1..100 | ForEach-Object { [pscustomobject]@{ N = $_ } } | Select-Object -First 10 | Sort-Object N | Select-Object -First 3");

        Assert.Empty(errors);
        Assert.Equal([2, 2, null, 4, null], report!.Stages.Select(s => s.StoppedBy));
        Assert.Equal("stopped", report.Stages[1].NextStage);
    }

    /// <summary>Behind a stage nothing is recorded of, nobody can say whether it stopped the pipeline or a later one did.</summary>
    [Fact]
    public async Task A_stop_that_came_through_an_uncaptured_stage_names_nobody()
    {
        var (_, _, errors, report) = await Run("1..100 | ForEach-Object { $_ } | & { process { $_ } } | Select-Object -First 3");

        Assert.Empty(errors);
        Assert.False(report!.Stages[2].Captured);
        Assert.All(report.Stages, s => Assert.Null(s.StoppedBy));
    }

    /// <summary>The filter had finished before anything was stopped: what it dropped is exact.</summary>
    [Fact]
    public async Task What_a_finished_filter_dropped_is_counted_although_a_later_stage_stopped()
    {
        var (_, _, errors, report) = await Run(
            $"Get-ChildItem -LiteralPath {Quoted} | Where-Object Length -gt 5 | Sort-Object Length | Select-Object -First 1");

        Assert.Empty(errors);
        Assert.Equal(("filtered", 1L), (report!.Stages[0].NextStage, report.Stages[0].Dropped));
        Assert.Equal(("stopped", (long?)null), (report.Stages[1].NextStage, report.Stages[1].Dropped)); // Sort still held one
    }

    /// <summary>A cancel of a LATER statement: the pipeline was over, so its drops and its stopper stand.</summary>
    [Fact]
    public async Task A_cancel_of_a_later_statement_says_nothing_of_the_pipeline()
    {
        async Task<XrayReport> CancelledAfter(string pipeline)
        {
            using var cancel = new CancellationTokenSource();
            XrayLateCancel.Source = cancel;
            XrayReport? report = null;
            await Record.ExceptionAsync(() => _host.ExecuteAsync(
                $"{pipeline}; $x = [{typeof(XrayLateCancel).FullName}]::Fire(); $y = Start-Sleep 600",
                _ => { }, _ => { }, _ => { }, cancel.Token, r => report = r).WaitAsync(TestTimeouts.Hang));
            Assert.True(cancel.IsCancellationRequested);
            Assert.NotNull(report);
            return report!;
        }

        var filter = await CancelledAfter($"Get-ChildItem -LiteralPath {Quoted} | Where-Object Length -gt 5");
        Assert.Equal(("filtered", 1L), (filter.Stages[0].NextStage, filter.Stages[0].Dropped));
        var first = await CancelledAfter("1..100 | Select-Object -First 3");
        Assert.Equal(1, first.Stages[0].StoppedBy);
    }

    private const string Rows = "1..100 | ForEach-Object { [pscustomobject]@{ N = $_ } }";

    /// <summary>
    /// The user's Ctrl+C while the pipeline runs, fired by one of its stages, which then blocks until it takes
    /// effect. Past a <c>-First</c> PowerShell tells the commands of the pipeline nothing of such a cancel.
    /// </summary>
    private async Task<XrayReport> CancelledDuring(string pipeline)
    {
        using var cancel = new CancellationTokenSource();
        XrayLateCancel.Source = cancel;
        XrayReport? report = null;
        await Record.ExceptionAsync(() => _host.ExecuteAsync(
            pipeline.Replace("CANCEL", $"[{typeof(XrayLateCancel).FullName}]::Fire(); Start-Sleep 600"),
            _ => { }, _ => { }, _ => { }, cancel.Token, r => report = r).WaitAsync(TestTimeouts.Hang));
        Assert.True(cancel.IsCancellationRequested);
        Assert.NotNull(report);
        return report!;
    }

    [Fact]
    public async Task A_cancel_while_the_pipeline_runs_names_nobody()
    {
        var report = await CancelledDuring("1..100 | ForEach-Object { CANCEL } | Sort-Object");

        Assert.All(report.Stages, s => Assert.Null(s.StoppedBy));
    }

    /// <summary>
    /// Runs <paramref name="command"/> with the daemon's own prompt broker; its question is dismissed or never
    /// answered. The daemon's stop that follows is held back until the command is over, as nothing makes it get there
    /// first: PowerShell itself marks the pipeline as stopping when a host's prompt ends like that.
    /// </summary>
    private async Task<XrayReport> PromptEnded(string command, bool timedOut)
    {
        var time = new ArmedClock();
        var broker = new ConsolePromptBroker(time);
        var stops = new ConcurrentQueue<string>();
        var prompts = broker.For("sm-1", "ex-1", new ConsolePromptBroker.Reporter(
            _ => Task.CompletedTask, _ => { }, stops.Enqueue));
        XrayReport? report = null;
        var run = Record.ExceptionAsync(() => _host.ExecuteAsync(command, _ => { }, _ => { }, _ => { },
            CancellationToken.None, r => report = r, prompts));

        await time.Armed.Task.WaitAsync(TestTimeouts.Hang);
        if (timedOut) time.Advance(broker.AnswerBudget);
        else Assert.True(broker.TryAnswer(Assert.Single(broker.OpenFor("sm-1")).PromptId, null));
        Assert.IsAssignableFrom<PipelineStoppedException>(await run.WaitAsync(TestTimeouts.Hang));

        Assert.Equal(timedOut ? ConsolePromptBroker.TimedOutMessage(broker.AnswerBudget) : ConsolePromptBroker.CancelledMessage,
            Assert.Single(stops));
        Assert.NotNull(report);
        return report!;
    }

    /// <summary>Says when the question's time to answer has started to run, so the test never moves the clock too soon.</summary>
    private sealed class ArmedClock : FakeTimeProvider
    {
        public TaskCompletionSource Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Armed.TrySetResult();
            return timer;
        }
    }

    [Theory]
    [InlineData("Read-Host", false)]
    [InlineData("Read-Host", true)]
    [InlineData("Read-Host -AsSecureString", false)]
    [InlineData("Get-Credential", false)]
    [InlineData("Write-Error", false)] // a mandatory parameter nobody gave
    [InlineData("$Host.UI.PromptForChoice('c', 'm', [System.Management.Automation.Host.ChoiceDescription[]]('&a', '&b'), 0)", false)]
    public async Task A_question_nobody_answered_names_nobody(string question, bool timedOut)
    {
        var report = await PromptEnded($"1..3 | ForEach-Object {{ {question} }} | Sort-Object", timedOut);

        Assert.Equal(3, report.Stages.Count);
        Assert.All(report.Stages, s => Assert.Null(s.StoppedBy));
    }

    /// <summary>The question came after the pipeline, which its own -First had stopped.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_question_of_a_later_statement_leaves_the_stopper_named(bool timedOut)
    {
        var report = await PromptEnded("1..100 | Select-Object -First 3; $x = Read-Host", timedOut);

        Assert.Equal(1, report.Stages[0].StoppedBy);
    }

    [Fact]
    public async Task A_cancel_claims_no_drop_of_what_a_stage_held_back()
    {
        var report = await CancelledDuring(
            $"{Rows} | Select-Object -SkipLast 2 | ForEach-Object {{ $_; if ($_.N -eq 3) {{ CANCEL }} }}");

        var held = report.Stages[1];
        Assert.Equal((5L, 3L), (held.Count, report.Stages[2].Count));
        Assert.Equal(("stopped", (long?)null), (held.NextStage, held.Dropped));
    }

    [Theory]
    [InlineData("Where-Object { $_ }", "filtered", 1L)]
    [InlineData("Where-Object { $true }", "passed", 0L)]
    public async Task A_null_is_followed_like_any_object(string filter, string next, long dropped)
    {
        // Followed by a stage of its own and as the last one: a tap records the first, the engine the other.
        foreach (var after in new[] { "", " | Where-Object { $true }" })
        {
            var (_, _, errors, report) = await Run($"$null, 'x' | {filter}{after}");

            Assert.Empty(errors);
            Assert.Equal(2, report!.Stages[0].Count);
            Assert.Equal((next, (long?)dropped), (report.Stages[0].NextStage, report.Stages[0].Dropped));
        }
    }

    [Fact]
    public async Task A_cancel_after_a_First_does_not_blame_the_stage_that_was_running()
    {
        var report = await CancelledDuring($"{Rows} | Select-Object -First 3 | Sort-Object N | ForEach-Object {{ $_; CANCEL }}");

        Assert.Equal([2, 2, null, null, null], report.Stages.Select(s => s.StoppedBy));
    }

    /// <summary>The last stage was still handing on what it had held: the rest of that was cut off, not dropped.</summary>
    [Fact]
    public async Task A_cancel_after_a_First_claims_no_drop_of_what_the_last_stage_still_held()
    {
        await Run("function Invoke-XrayHold([scriptblock]$Then) { end { $held = @($input); $held[0]; & $Then } }");
        var report = await CancelledDuring($"{Rows} | Select-Object -First 3 | Invoke-XrayHold -Then {{ CANCEL }}");

        var first = report.Stages[2];
        Assert.Equal((3L, 1L), (first.Count, report.Stages[3].Count));
        Assert.Equal(("stopped", (long?)null), (first.NextStage, first.Dropped));
    }

    [Fact]
    public async Task A_single_command_has_no_xray_and_the_recorder_is_cleared()
    {
        var (_, _, _, report) = await Run("Get-Date");
        Assert.Null(report);

        await Run("1..3 | Sort-Object");
        Assert.Null(_host.GetVariable(XrayTapCommand.RecorderVariable));
    }

    [Fact]
    public async Task Rows_are_retained_for_selection_by_their_id()
    {
        var (objects, _, _, _) = await Run($"Get-ChildItem -LiteralPath {Quoted}", xray: false);

        var (found, missing) = _host.ResultObjects.Resolve(objects.Select(o => o.Id));
        Assert.Empty(missing);
        Assert.All(found, f => Assert.IsType<FileInfo>(f.BaseObject));
        var plan = ObjectEditMap.Plan(found[0], "Name", "renamed.txt");
        Assert.True(plan.Editable);
        Assert.StartsWith("Rename-Item -LiteralPath ", plan.Command);
    }
}

/// <summary>Lets a script cancel its own command, from another thread as the user's Ctrl+C comes.</summary>
public static class XrayLateCancel
{
    public static CancellationTokenSource? Source { get; set; }

    public static void Fire()
    {
        var source = Source!;
        _ = Task.Run(source.Cancel);
    }
}
