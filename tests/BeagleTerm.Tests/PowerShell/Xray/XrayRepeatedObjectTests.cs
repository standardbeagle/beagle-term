using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Xray;
using Xunit;

namespace BeagleTerm.Tests.PowerShell.Xray;

/// <summary>
/// The same object emitted more than once (<c>$p, $p | Where-Object { … }</c>, a repeated string literal): each time
/// counts by itself, as in the stage's own count. No runspace.
/// </summary>
public class XrayRepeatedObjectTests
{
    private sealed class Item(string name)
    {
        public override string ToString() => name;
    }

    private static ObjectData Row(PSObject o) => new()
    {
        Id = Guid.NewGuid().ToString(),
        TypeName = o.TypeNames[0],
        DisplayName = o.ToString(),
        Kind = ObjectKind.Generic,
    };

    private readonly XrayRecorder _rec = new(2, Row);
    private readonly PSObject _a = new(new Item("a"));
    private readonly PSObject _b = new(new Item("b"));

    private XrayStage First() => _rec.Build(["src", "next"], [true, true]).Stages[0];

    [Fact]
    public void Both_dropped_counts_two()
    {
        _rec.Record(0, _a);
        _rec.Record(0, _a);
        _rec.Completed(0);

        var stage = First();

        Assert.Equal("filtered", stage.NextStage);
        Assert.Equal(2, stage.Count);
        Assert.Equal(2, stage.Dropped);
        Assert.Equal(stage.Samples.Select(s => s.Id), stage.DroppedSampleIds);
    }

    [Fact]
    public void One_kept_and_one_dropped_is_one_drop()
    {
        // $a, $b, $a | Select-Object -Unique: the second $a is dropped.
        _rec.Record(0, _a); _rec.Record(1, _a);
        _rec.Record(0, _b); _rec.Record(1, _b);
        _rec.Record(0, _a);
        _rec.Completed(0);

        var stage = First();

        Assert.Equal("filtered", stage.NextStage);
        Assert.Equal(1, stage.Dropped);
        Assert.Equal([stage.Samples[2].Id], stage.DroppedSampleIds);
    }

    [Fact]
    public void The_first_dropped_and_the_second_kept_marks_the_first()
    {
        // $a, $a | Select-Object -Skip 1
        _rec.Record(0, _a);
        _rec.Record(0, _a); _rec.Record(1, _a);
        _rec.Completed(0);

        var stage = First();

        Assert.Equal(1, stage.Dropped);
        Assert.Equal([stage.Samples[0].Id], stage.DroppedSampleIds);
    }

    [Fact]
    public void Every_time_handed_on_passed_in_any_order()
    {
        // $a, $b, $a | Sort-Object: all three come out at the end.
        foreach (var o in new[] { _a, _b, _a }) _rec.Record(0, o);
        foreach (var o in new[] { _a, _a, _b }) _rec.Record(1, o);
        _rec.Completed(0);

        var stage = First();

        Assert.Equal("passed", stage.NextStage);
        Assert.Equal(0, stage.Dropped);
        Assert.Empty(stage.DroppedSampleIds);
    }

    [Fact]
    public void Handed_on_more_often_than_it_came_is_no_drop()
    {
        _rec.Record(0, _a); _rec.Record(1, _a); _rec.Record(1, _a); // ForEach-Object { $_; $_ }
        _rec.Completed(0);

        var stage = First();

        Assert.Equal("passed", stage.NextStage);
        Assert.Equal(0, stage.Dropped);
    }
}
