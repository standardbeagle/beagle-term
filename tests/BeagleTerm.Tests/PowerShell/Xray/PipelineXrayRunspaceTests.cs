using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Xray;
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

    public PipelineXrayRunspaceTests(SharedPowerShellHostFixture fixture)
    {
        _host = fixture.Host;
        _dir = Directory.CreateTempSubdirectory("beagle-xray-").FullName;
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "1234567890");
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "12");
        File.WriteAllText(Path.Combine(_dir, "c.txt"), "1234567890123");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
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
