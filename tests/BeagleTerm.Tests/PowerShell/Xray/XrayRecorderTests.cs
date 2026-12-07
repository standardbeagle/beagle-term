using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Xray;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>
/// The recorder's arithmetic: counts past every limit, samples bounded, and "dropped" found by identity — the same
/// object re-emitted downstream was kept; an object the next stage made itself means it transformed. No runspace.
/// </summary>
public class XrayRecorderTests
{
    private sealed class Item(string name)
    {
        public string Name { get; } = name;
        public override string ToString() => Name;
    }

    private static ObjectData Row(PSObject o) => new()
    {
        Id = Guid.NewGuid().ToString(),
        TypeName = o.TypeNames[0],
        DisplayName = o.ToString(),
        Kind = ObjectKind.Generic,
    };

    private static PSObject[] Items(int n) => Enumerable.Range(0, n).Select(i => new PSObject(new Item($"i{i}"))).ToArray();

    [Fact]
    public void A_filter_reports_what_it_dropped_and_which_samples()
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(5);
        foreach (var i in items) rec.Record(0, i);
        rec.Record(1, items[1]);
        rec.Record(1, items[3]);

        var report = rec.Build(["Get-Thing", "Where …"], [true, true]);

        var first = report.Stages[0];
        Assert.Equal(5, first.Count);
        Assert.Equal("filtered", first.NextStage);
        Assert.Equal(3, first.Dropped);
        Assert.Equal(3, first.DroppedSampleIds.Count);
        Assert.DoesNotContain(first.Samples[1].Id, first.DroppedSampleIds);
        Assert.Equal("final", report.Stages[1].NextStage);
        Assert.Equal(2, report.Stages[1].Count);
    }

    [Fact]
    public void A_stage_that_lets_everything_through_passed()
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(3);
        foreach (var i in items) rec.Record(0, i);
        foreach (var i in items.Reverse()) rec.Record(1, i); // Sort: same objects, other order

        var stage = rec.Build(["a", "b"], [true, true]).Stages[0];

        Assert.Equal("passed", stage.NextStage);
        Assert.Equal(0, stage.Dropped);
    }

    [Fact]
    public void A_stage_that_emits_its_own_objects_transformed_and_says_no_dropped_count()
    {
        var rec = new XrayRecorder(2, Row);
        foreach (var i in Items(3)) rec.Record(0, i);
        rec.Record(1, new PSObject("i0")); // Select Name / ForEach-Object: a new object

        var stage = rec.Build(["a", "b"], [true, true]).Stages[0];

        Assert.Equal("transformed", stage.NextStage);
        Assert.Null(stage.Dropped);
        Assert.Empty(stage.DroppedSampleIds);
    }

    [Fact]
    public void Counts_go_on_past_the_sample_and_identity_limits()
    {
        var rec = new XrayRecorder(2, Row, samplesPerStage: 4, identityPerStage: 10);
        var items = Items(50);
        foreach (var i in items) rec.Record(0, i);
        rec.Record(1, items[0]);

        var stage = rec.Build(["a", "b"], [true, true]).Stages[0];

        Assert.Equal(50, stage.Count);
        Assert.Equal(4, stage.Samples.Count);
        Assert.True(stage.SamplesTruncated);
        // Too many to follow: never a guessed number.
        Assert.Equal("unknown", stage.NextStage);
        Assert.Null(stage.Dropped);
    }

    [Fact]
    public void Samples_stop_at_the_byte_budget()
    {
        var rec = new XrayRecorder(1, _ => null, bytesPerStage: 2_000);
        for (var i = 0; i < 100; i++) rec.Record(0, new PSObject(new string('x', 300)));

        var stage = rec.Build(["a"], [true]).Stages[0];

        Assert.Equal(100, stage.Count);
        Assert.True(stage.Samples.Count < 10);
        Assert.True(stage.SamplesTruncated);
    }

    [Fact]
    public void A_scalar_becomes_a_Value_row_and_types_are_counted()
    {
        var rec = new XrayRecorder(1, _ => null);
        rec.Record(0, PSObject.AsPSObject("hello"));
        rec.Record(0, PSObject.AsPSObject(3));
        rec.Record(0, null);

        var stage = rec.Build(["a"], [true]).Stages[0];

        Assert.Equal("hello", stage.Samples[0].ColumnValues[0]);
        Assert.Equal(["System.String", "System.Int32", "$null"], stage.Types.Select(t => t.Name));
    }

    [Fact]
    public void An_uncaptured_neighbour_makes_the_relation_unknown()
    {
        var rec = new XrayRecorder(3, Row);
        var items = Items(2);
        foreach (var i in items) rec.Record(0, i);

        var report = rec.Build(["a", "native", "c"], [true, false, true]);

        Assert.Equal("unknown", report.Stages[0].NextStage);
        Assert.False(report.Stages[1].Captured);
    }

    [Fact]
    public void A_converter_that_throws_never_reaches_the_pipeline()
    {
        var rec = new XrayRecorder(1, _ => throw new InvalidOperationException("getter"));
        rec.Record(0, new PSObject(new Item("x")));

        var stage = rec.Build(["a"], [true]).Stages[0];
        Assert.Equal(1, stage.Count);
    }

    [Fact]
    public void An_out_of_range_stage_is_ignored()
    {
        var rec = new XrayRecorder(1, Row);
        rec.Record(5, new PSObject(1));
        rec.Record(-1, new PSObject(1));
        Assert.Equal(0, rec.Build(["a"], [true]).Stages[0].Count);
    }
}
