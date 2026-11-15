using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Retention bound for a <see cref="BeagleJob"/>'s output/error/warning queues.
///
/// The queues were unbounded, so a runaway job (<c>while($true){"spam"}</c>, a chatty build,
/// a tail) grew the daemon's heap until it was killed — and nothing drains them unless the
/// user opens the job panel. This is the last unbounded retention site in the app; the rest
/// were capped in the 2026-07-26 sweep (docs/solutions/…/silent-accumulation-sweep).
///
/// The cap deliberately keeps the OLDEST entries and drops the newest overflow, which is the
/// opposite of the PTY/output-tail caps. A job's first output is its diagnostically valuable
/// part (the command that failed, the first error); by the time a runaway job has emitted a
/// million lines, line 999,999 tells you nothing that line 1,000 didn't. Dropping the tail
/// also means a job that overflows once cannot push its own early output out of view.
///
/// Truncation is never silent: <see cref="JobOutput.DroppedCount"/> reports what was
/// discarded, so a caller can say the view is partial instead of implying completeness.
/// </summary>
public class BeagleJobOutputBoundTests
{
    private static BeagleJob NewJob() => new(1, "Job1", "Write-Output 'x'", workingDirectory: null);

    [Fact]
    public void Output_BeyondCap_StaysBounded_AndKeepsOldest()
    {
        using var job = NewJob();
        var cap = BeagleJob.MaxRetainedPerStream;

        for (int i = 0; i < cap + 250; i++)
            job.RecordOutputForTest($"line-{i}");

        var received = job.Receive();

        Assert.Equal(cap, received.Output.Count);
        Assert.Equal("line-0", received.Output[0]);
        Assert.Equal($"line-{cap - 1}", received.Output[^1]);
    }

    /// <summary>
    /// The read an open job panel uses. A refresh used to ask for a `keep` snapshot — everything
    /// retained, again — and the panel appended it, doubling the output on every click.
    /// </summary>
    [Fact]
    public void CursorRead_ReturnsOnlyWhatIsNew_AndConsumesNothing()
    {
        using var job = NewJob();
        job.RecordOutputForTest("a");
        job.RecordOutputForTest("b");
        job.RecordErrorForTest("e1");

        var first = job.ReceiveAfter(default);
        Assert.Equal(new object[] { "a", "b" }, first.Output);
        Assert.Equal(new[] { "e1" }, first.Errors);
        Assert.Equal(new JobOutputCursor(2, 1, 0), first.Next);

        // Nothing new: a refresh repeats nothing.
        var idle = job.ReceiveAfter(first.Next!.Value);
        Assert.Empty(idle.Output);
        Assert.Empty(idle.Errors);
        Assert.Equal(first.Next, idle.Next);

        job.RecordOutputForTest("c");
        var second = job.ReceiveAfter(first.Next.Value);
        Assert.Equal(new object[] { "c" }, second.Output);

        // Not consumed: Receive-Job (and any other reader) still gets the whole job.
        Assert.Equal(new object[] { "a", "b", "c" }, job.Receive().Output);
    }

    [Fact]
    public void CursorRead_SurvivesAConsumingReadBySomeoneElse()
    {
        using var job = NewJob();
        job.RecordOutputForTest("a");
        job.RecordOutputForTest("b");
        var cursor = job.ReceiveAfter(default).Next!.Value;

        // Receive-Job without -Keep takes the head away...
        job.Receive();
        job.RecordOutputForTest("c");

        // ...and the cursor still means "after the second entry", not "after index 2 of what is left".
        var next = job.ReceiveAfter(cursor);
        Assert.Equal(new object[] { "c" }, next.Output);
        Assert.Equal(3, next.Next!.Value.Output);
    }

    [Fact]
    public void CursorRead_ReportsTheTotalLoss_EveryTime()
    {
        using var job = NewJob();
        for (int i = 0; i < BeagleJob.MaxRetainedPerStream + 9; i++)
            job.RecordOutputForTest($"line-{i}");

        var first = job.ReceiveAfter(default);
        Assert.Equal(9, first.DroppedCount);
        // A total to replace, not an increment to add: asking again reports the same figure.
        Assert.Equal(9, job.ReceiveAfter(first.Next!.Value).DroppedCount);
    }

    [Fact]
    public void Output_BeyondCap_ReportsDroppedCount()
    {
        using var job = NewJob();
        var cap = BeagleJob.MaxRetainedPerStream;

        for (int i = 0; i < cap + 37; i++)
            job.RecordOutputForTest($"line-{i}");

        Assert.Equal(37, job.Receive().DroppedCount);
    }

    [Fact]
    public void Errors_AndWarnings_AreBoundedIndependently()
    {
        using var job = NewJob();
        var cap = BeagleJob.MaxRetainedPerStream;

        for (int i = 0; i < cap + 10; i++)
        {
            job.RecordErrorForTest($"err-{i}");
            job.RecordWarningForTest($"warn-{i}");
        }

        var received = job.Receive();

        Assert.Equal(cap, received.Errors.Count);
        Assert.Equal(cap, received.Warnings.Count);
        Assert.Equal("err-0", received.Errors[0]);
        Assert.Equal("warn-0", received.Warnings[0]);
        // Each stream overflowed by 10, so the reported drop covers all three streams.
        Assert.Equal(20, received.DroppedCount);
    }

    [Fact]
    public void UnderCap_DropsNothing_AndPreservesOrder()
    {
        using var job = NewJob();

        for (int i = 0; i < 5; i++)
            job.RecordOutputForTest($"line-{i}");

        var received = job.Receive();

        Assert.Equal(5, received.Output.Count);
        Assert.Equal(0, received.DroppedCount);
        Assert.Equal("line-0", received.Output[0]);
        Assert.Equal("line-4", received.Output[^1]);
    }

    [Fact]
    public void Receive_WithoutKeep_ClearsTheDropTally_SoItIsNotDoubleReported()
    {
        using var job = NewJob();
        var cap = BeagleJob.MaxRetainedPerStream;

        for (int i = 0; i < cap + 12; i++)
            job.RecordOutputForTest($"line-{i}");

        Assert.Equal(12, job.Receive().DroppedCount);

        // The drop was already reported and the queue drained; a second read must not
        // re-report the same loss.
        Assert.Equal(0, job.Receive().DroppedCount);
    }

    [Fact]
    public void Receive_WithKeep_RetainsTheDropTally_ForTheNextReader()
    {
        using var job = NewJob();
        var cap = BeagleJob.MaxRetainedPerStream;

        for (int i = 0; i < cap + 8; i++)
            job.RecordOutputForTest($"line-{i}");

        // keep: true peeks without consuming, so the tally must survive for the real read.
        Assert.Equal(8, job.Receive(keep: true).DroppedCount);
        Assert.Equal(8, job.Receive(keep: true).DroppedCount);
        Assert.Equal(8, job.Receive().DroppedCount);
    }

    /// <summary>
    /// The entry cap bounds a COUNT; ten thousand one-megabyte strings are ten gigabytes. Output is
    /// capped by estimated bytes too, and a consuming read gives the budget back.
    /// </summary>
    [Fact]
    public void LargeEntries_AreBoundedByBytes_AndAConsumingReadFreesTheBudget()
    {
        using var job = NewJob();
        var big = new string('x', 1024 * 1024); // ~2 MB each
        for (int i = 0; i < 40; i++)
            job.RecordOutputForTest(big);

        Assert.True(job.RetainedBytes <= BeagleJob.MaxRetainedBytes, $"retained {job.RetainedBytes:N0} bytes");
        var first = job.Receive();
        Assert.InRange(first.Output.Count, 1, 39);
        Assert.Equal(40 - first.Output.Count, first.DroppedCount);
        Assert.Equal(0, job.RetainedBytes);

        job.RecordOutputForTest(big);
        Assert.Single(job.Receive().Output);
    }

    [Fact]
    public void ErrorsAndWarnings_ShareTheByteBudget()
    {
        using var job = NewJob();
        var big = new string('e', 1024 * 1024);
        for (int i = 0; i < 20; i++)
        {
            job.RecordErrorForTest(big);
            job.RecordWarningForTest(big);
        }

        Assert.True(job.RetainedBytes <= BeagleJob.MaxRetainedBytes, $"retained {job.RetainedBytes:N0} bytes");
        Assert.True(job.Receive().DroppedCount > 0);
    }
}

/// <summary>
/// The user-facing <c>Receive-Job</c> cmdlet must not hand back a truncated result as if it were
/// complete. Driven through a real runspace so the actual JobFunctions.ps1 the user calls is
/// exercised, not just the C# contract underneath it.
/// </summary>
[Collection("PsRunspaceSerial")]
public class ReceiveJobTruncationWarningTests
{
    [Fact]
    public async Task ReceiveJob_WhenOutputWasDropped_WarnsThatOutputIsIncomplete()
    {
        var jobManager = new BeagleJobManager();
        using var host = new PowerShellHost("job-truncation", jobManager, noPsBashProfile: true);

        var job = jobManager.StartJob("Start-Sleep -Milliseconds 1", name: "capped");
        for (int i = 0; i < BeagleJob.MaxRetainedPerStream + 5; i++)
            job.RecordOutputForTest($"line-{i}");

        var warnings = new List<string>();
        await host.ExecuteAsync(
            $"Receive-Job -Id {job.Id}",
            onOutput: block =>
            {
                if (block.Stream == OutputStream.Warning) warnings.Add(block.Content);
            },
            onObject: _ => { },
            onError: _ => { });

        Assert.Contains(warnings, w => w.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
        // The exact count, not just any "5" (the job id could also be 5).
        Assert.Contains(warnings, w => w.Contains("5 later entries", StringComparison.Ordinal));

        jobManager.Dispose();
    }
}
