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
        rec.Completed(0);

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
        rec.Completed(0);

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
        rec.Completed(0);

        var stage = rec.Build(["a", "b"], [true, true]).Stages[0];

        Assert.Equal("transformed", stage.NextStage);
        Assert.Null(stage.Dropped);
        Assert.Empty(stage.DroppedSampleIds);
    }

    [Fact]
    public void A_filter_that_ran_to_its_end_names_no_stopper()
    {
        var rec = new XrayRecorder(3, Row);
        var items = Items(3);
        foreach (var i in items) rec.Record(0, i);
        rec.Completed(0);
        rec.Record(1, items[0]);
        rec.Record(1, items[2]);
        rec.Completed(1);
        rec.Record(2, items[0]);
        rec.Record(2, items[2]);

        var report = rec.Build(["a", "b", "c"], [true, true, true]);

        Assert.Equal("filtered", report.Stages[0].NextStage);
        Assert.Equal(1, report.Stages[0].Dropped); // the LAST object, dropped by a filter that finished, is a drop
        Assert.All(report.Stages, s => Assert.Null(s.StoppedBy));
    }

    [Fact]
    public void Select_First_after_Sort_is_reported_as_a_stop_never_as_Sort_dropping_what_it_had_not_emitted_yet()
    {
        // Get-ChildItem | Sort-Object | Select-Object -First 2: Get-ChildItem ends, Sort reads all three and starts
        // emitting, Select takes two and stops the pipeline. Sort's tap never reaches its end.
        var rec = new XrayRecorder(3, Row);
        var items = Items(3);
        foreach (var i in items) rec.Record(0, i);
        rec.Completed(0);
        rec.Record(1, items[2]);
        rec.Record(1, items[0]);
        rec.Record(2, items[2]);
        rec.Record(2, items[0]);
        rec.BrokenByNext(1);

        var report = rec.Build(["gci", "sort", "select -first 2"], [true, true, true]);
        var (source, sort, select) = (report.Stages[0], report.Stages[1], report.Stages[2]);

        // items[1] reached Sort and was cut off by the stop: not a drop, and nothing can say otherwise.
        Assert.Equal("stopped", source.NextStage);
        Assert.Null(source.Dropped);
        Assert.Empty(source.DroppedSampleIds);
        Assert.Null(source.StoppedBy); // it ran to its end
        Assert.Equal("stopped", sort.NextStage);
        Assert.Equal(0, sort.Dropped);
        Assert.Equal(2, sort.StoppedBy);
        Assert.Equal("final", select.NextStage);
        Assert.Null(select.StoppedBy);
    }

    [Fact]
    public void A_stop_mid_stream_keeps_real_drops_and_forgives_only_the_object_in_flight()
    {
        // 1..N | Where-Object { odd } | Select-Object -Skip 1 -First 1: Where drops the evens as they come; Select
        // skips the first odd, takes the second and stops while Where hands it on. Neither tap reaches its end.
        var rec = new XrayRecorder(3, Row);
        var items = Items(5);
        rec.Record(0, items[0]); rec.Record(1, items[0]);
        rec.Record(0, items[1]);
        rec.Record(0, items[2]); rec.Record(1, items[2]); rec.Record(2, items[2]);
        rec.BrokenByNext(1);
        rec.BrokenByNext(0);

        var report = rec.Build(["src", "where", "select -skip 1 -first 1"], [true, true, true]);

        Assert.Equal("filtered", report.Stages[0].NextStage);
        Assert.Equal(1, report.Stages[0].Dropped);              // items[1], dropped by Where
        Assert.Equal([report.Stages[0].Samples[1].Id], report.Stages[0].DroppedSampleIds);
        Assert.Equal(2, report.Stages[0].StoppedBy);
        Assert.Equal("filtered", report.Stages[1].NextStage);    // Select's -Skip 1 is a real drop
        Assert.Equal(1, report.Stages[1].Dropped);
        Assert.Equal(2, report.Stages[1].StoppedBy);
    }

    [Fact]
    public void The_stopper_stopping_on_an_object_it_did_not_take_is_not_a_drop()
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(3);
        foreach (var i in items) rec.Record(0, i);   // the third was in flight when the next stage stopped
        rec.Record(1, items[0]);
        rec.Record(1, items[1]);
        rec.BrokenByNext(0);

        var stage = rec.Build(["a", "b"], [true, true]).Stages[0];

        Assert.Equal("stopped", stage.NextStage);
        Assert.Equal(0, stage.Dropped);
        Assert.Equal(1, stage.StoppedBy);
    }

    [Fact]
    public void A_cancelled_command_names_no_stopper_and_no_drop()
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(2);
        foreach (var i in items) rec.Record(0, i);

        rec.Record(1, items[0]); // the second was being handed on when the cancel came
        rec.BrokenByNext(0);
        rec.Cancelled();

        var stages = rec.Build(["a", "b"], [true, true]).Stages;

        Assert.All(stages, s => Assert.Null(s.StoppedBy));
        Assert.Equal(("stopped", 0L), (stages[0].NextStage, stages[0].Dropped));
    }

    /// <summary>Get-ChildItem | Sort-Object, cancelled while the first still runs, or while Sort hands its objects on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_a_cancelled_sort_still_held_is_no_drop(bool emitting)
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(5);
        foreach (var i in items) rec.Record(0, i);
        if (emitting)
        {
            rec.Completed(0);
            rec.Record(1, items[3]);
        }

        rec.Cancelled();

        var stage = rec.Build(["gci", "sort"], [true, true]).Stages[0];

        Assert.Equal(("stopped", (long?)null), (stage.NextStage, stage.Dropped));
        Assert.Empty(stage.DroppedSampleIds);
    }

    [Fact]
    public void A_drop_before_a_cancel_that_came_between_two_objects_is_counted()
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(2);
        rec.Record(0, items[0]); rec.Record(1, items[0]);
        rec.Record(0, items[1]); // dropped, and the source was at work on its next one

        rec.Cancelled();

        var stage = rec.Build(["src", "where"], [true, true]).Stages[0];

        Assert.Equal(("filtered", 1L), (stage.NextStage, stage.Dropped));
    }

    /// <summary>
    /// … | Select-Object -SkipLast 2 | …, cut short: the last two are still waiting in there. A stage that has handed
    /// on an object after it was given others holds back, and what it has not handed on may be waiting or dropped.
    /// </summary>
    [Theory]
    [InlineData(false)] // a cancel between two objects
    [InlineData(true)]  // a stop while it handed one on
    public void What_a_stage_that_holds_back_still_held_is_no_drop(bool midObject)
    {
        var rec = new XrayRecorder(3, Row);
        var items = Items(5);
        for (var i = 0; i < items.Length; i++)
        {
            rec.Record(0, items[i]);
            if (i < 2) continue;
            rec.Record(1, items[i - 2]);
            rec.Record(2, items[i - 2]);
        }
        if (midObject) { rec.BrokenByNext(1); rec.BrokenByNext(0); }
        else rec.Cancelled();

        var stage = rec.Build(["src", "select -skiplast 2", "next"], [true, true, true]).Stages[0];

        Assert.Equal(("stopped", (long?)null), (stage.NextStage, stage.Dropped));
        Assert.Empty(stage.DroppedSampleIds);
    }

    /// <summary>It came to its end, so nothing waits in it any more: what it did not hand on it dropped.</summary>
    [Fact]
    public void What_a_finished_stage_that_held_back_did_not_hand_on_is_dropped()
    {
        var rec = new XrayRecorder(3, Row);
        var items = Items(3);
        rec.Record(0, items[0]);
        rec.Record(0, items[1]);
        rec.Record(0, items[2]); rec.Record(1, items[0]); rec.Record(2, items[0]);
        rec.Completed(0);
        rec.Completed(1);

        var stage = rec.Build(["src", "select -skiplast 2", "next"], [true, true, true]).Stages[0];

        Assert.Equal(("filtered", 2L), (stage.NextStage, stage.Dropped));
    }

    [Fact]
    public void A_dropped_null_is_a_drop()
    {
        var rec = new XrayRecorder(2, Row);
        var item = Items(1)[0];
        rec.Record(0, null);
        rec.Record(0, item); rec.Record(1, item);
        rec.Completed(0);

        var stage = rec.Build(["src", "where"], [true, true]).Stages[0];

        Assert.Equal(("filtered", 1L), (stage.NextStage, stage.Dropped));
        Assert.Equal([stage.Samples[0].Id], stage.DroppedSampleIds);
    }

    [Fact]
    public void A_null_handed_on_passed()
    {
        var rec = new XrayRecorder(2, Row);
        var item = Items(1)[0];
        rec.Record(0, null); rec.Record(1, null);
        rec.Record(0, item); rec.Record(1, item);
        rec.Completed(0);

        var stage = rec.Build(["src", "where"], [true, true]).Stages[0];

        Assert.Equal(("passed", 0L), (stage.NextStage, stage.Dropped));
    }

    /// <summary>$null, 'a', 'b' | ForEach-Object { $_.Typo }: the nulls it made are its own, and 'a' was not dropped.</summary>
    [Fact]
    public void Nulls_the_next_stage_made_itself_transformed()
    {
        var rec = new XrayRecorder(2, Row);
        rec.Record(0, null); rec.Record(1, null);
        foreach (var item in Items(2)) { rec.Record(0, item); rec.Record(1, null); }
        rec.Completed(0);

        var stage = rec.Build(["src", "foreach"], [true, true]).Stages[0];

        Assert.Equal(("transformed", (long?)null), (stage.NextStage, stage.Dropped));
    }

    /// <summary>A null in flight when the pipeline was cut short is no drop, like any other object.</summary>
    [Fact]
    public void A_null_in_flight_is_no_drop()
    {
        var rec = new XrayRecorder(2, Row);
        var item = Items(1)[0];
        rec.Record(0, item); rec.Record(1, item);
        rec.Record(0, null);
        rec.BrokenByNext(0);

        var stage = rec.Build(["src", "next"], [true, true]).Stages[0];

        Assert.Equal(("stopped", 0L), (stage.NextStage, stage.Dropped));
    }

    /// <summary>A cancel while the stages behind a -First still work leaves the one that stopped the source named.</summary>
    [Fact]
    public void A_cancel_after_a_stop_keeps_that_stopper()
    {
        var rec = new XrayRecorder(3, Row);
        var items = Items(2);
        rec.Record(0, items[0]);
        rec.BrokenByNext(0);         // Select-Object -First 1 has what it wants; Sort-Object gets its input's end
        rec.Record(1, items[0]);
        rec.Completed(1);
        rec.Cancelled();

        Assert.Equal([1, null, null], rec.Build(["src", "select", "sort"], [true, true, true]).Stages.Select(s => s.StoppedBy));
    }

    /// <summary>A script stage can catch what a later one threw, and go on: that broke nothing off.</summary>
    [Fact]
    public void A_break_the_stage_went_on_after_stopped_nothing()
    {
        var rec = new XrayRecorder(2, Row);
        var items = Items(2);
        rec.Record(0, items[0]);
        rec.BrokenByNext(0);
        rec.Record(0, items[1]);     // went on, then failed by itself: its tap never ended

        Assert.Null(rec.Build(["a", "b"], [true, true]).Stages[0].StoppedBy);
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
