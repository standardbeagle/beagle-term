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
    public void ReceiveJob_WhenOutputWasDropped_WarnsThatOutputIsIncomplete()
    {
        var jobManager = new BeagleJobManager();
        using var host = new PowerShellHost("job-truncation", jobManager);

        var job = jobManager.StartJob("Start-Sleep -Milliseconds 1", name: "capped");
        for (int i = 0; i < BeagleJob.MaxRetainedPerStream + 5; i++)
            job.RecordOutputForTest($"line-{i}");

        var warnings = new List<string>();
        host.ExecuteAsync(
            $"Receive-Job -Id {job.Id}",
            onOutput: block =>
            {
                if (block.Stream == OutputStream.Warning) warnings.Add(block.Content);
            },
            onObject: _ => { },
            onError: _ => { }).GetAwaiter().GetResult();

        Assert.Contains(warnings, w => w.Contains("incomplete", StringComparison.OrdinalIgnoreCase));
        // The exact count, not just any "5" (the job id could also be 5).
        Assert.Contains(warnings, w => w.Contains("5 later entries", StringComparison.Ordinal));

        jobManager.Dispose();
    }
}
