using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Output retention for <see cref="BackgroundProcess"/>.
///
/// Every other retained collection in the app is bounded (<c>SessionManagerInstance</c> history at
/// 10 000 entries, <c>ApiService</c> at 500, <c>PowerShellExecutionEngine</c> at 10); this buffer
/// was the outlier, growing without limit for the whole lifetime of a long-lived GUI. A
/// backgrounded command that streams output (a build, a tail, a chatty loop) grew the desktop
/// app's heap until it was killed, and completed processes are only evicted by explicit user
/// action — so the buffer had no upper bound in time either.
///
/// Acceptance coverage: the buffer stays at its cap, keeps the NEWEST output (the tail is what a
/// user returning to a background job wants), and reports how much was discarded so the UI can
/// say so rather than silently lying about completeness.
/// </summary>
public class BackgroundProcessOutputBoundTests
{
    private static BackgroundProcess NewProcess() =>
        new(executionId: "exec-1", command: "build.ps1", sessionId: "sess-1");

    private static TerminalOutput Line(int i) =>
        new ErrorOutput($"line-{i}");

    [Fact]
    public void AddOutput_BeyondCap_StaysBounded_AndKeepsNewest()
    {
        var process = NewProcess();
        var cap = BackgroundProcess.MaxRetainedOutputs;

        for (int i = 0; i < cap + 500; i++)
            process.AddOutput(Line(i));

        Assert.Equal(cap, process.OutputCount);

        var outputs = process.GetOutputs();
        Assert.Equal(cap, outputs.Count);

        // Oldest 500 were evicted; the retained window is the newest `cap` lines, in order.
        Assert.Equal("line-500", ((ErrorOutput)outputs[0]).Message);
        Assert.Equal($"line-{cap + 499}", ((ErrorOutput)outputs[^1]).Message);
    }

    [Fact]
    public void AddOutput_BeyondCap_ReportsDroppedCount()
    {
        var process = NewProcess();
        var cap = BackgroundProcess.MaxRetainedOutputs;

        for (int i = 0; i < cap + 42; i++)
            process.AddOutput(Line(i));

        Assert.Equal(42, process.DroppedOutputCount);
    }

    [Fact]
    public void AddOutput_UnderCap_DropsNothing()
    {
        var process = NewProcess();

        for (int i = 0; i < 10; i++)
            process.AddOutput(Line(i));

        Assert.Equal(10, process.OutputCount);
        Assert.Equal(0, process.DroppedOutputCount);
        Assert.Equal("line-0", ((ErrorOutput)process.GetOutputs()[0]).Message);
    }
}
