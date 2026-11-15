using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The rendering pipeline's input <c>PSDataCollection</c> kept every format record it was given
/// until the sequence ended, so an endless <c>… | Format-List</c> (a tail, a watch loop) held every
/// row it had ever rendered. Records are now released as Out-String reads them, and one pipeline
/// takes at most <see cref="FormatRecordRenderer.MaxRecordsPerPipeline"/> before it is resumed.
/// </summary>
public class FormatRecordRendererBoundTests
{
    private static List<PSObject> FormatRecords(int rows)
    {
        using var rs = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault2());
        rs.Open();
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript($"1..{rows} | ForEach-Object {{ [pscustomobject]@{{ Row = \"row-$_\" }} }} | Format-List");
        return ps.Invoke().ToList();
    }

    [Fact]
    public async Task OpenSequence_DoesNotRetainRecordsAlreadyRendered()
    {
        var records = FormatRecords(2000);
        Assert.True(records.Count > 2000);
        using var renderer = new FormatRecordRenderer();
        var lines = new ConcurrentQueue<string>();

        // Everything but GroupEnd/FormatEnd: the sequence stays open, as it does while the
        // producing command is still running.
        foreach (var r in records.Take(records.Count - 2))
            renderer.Add(r, b => lines.Enqueue(b.Content));

        await EventWaiters.WaitForConditionAsync(
            () => renderer.RetainedInputRecords == 0, TimeSpan.FromSeconds(30),
            $"rendered records to be released (still holding {renderer.RetainedInputRecords})");
        renderer.EndCommand();
        Assert.Contains(lines, l => l.Contains("row-2000", StringComparison.Ordinal));
    }

    [Fact]
    public void LongSequence_IsResumedInBoundedPipelines_AndRendersEveryRow()
    {
        var records = FormatRecords(500);
        using var renderer = new FormatRecordRenderer { RecordLimit = 50 };
        var lines = new ConcurrentQueue<string>();

        foreach (var r in records)
        {
            renderer.Add(r, b => lines.Enqueue(b.Content));
            Assert.True(renderer.InputSlots <= 50 + 2, $"pipeline input held {renderer.InputSlots} slots");
        }
        renderer.EndCommand();

        var rendered = System.Text.RegularExpressions.Regex.Matches(string.Join("\n", lines), @"row-(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value))
            .ToList();
        Assert.Equal(Enumerable.Range(1, 500), rendered);
    }
}
