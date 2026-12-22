using System.Reflection;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("BeagleTerm.Tests.TestThreadFloorFramework", "BeagleTerm.Tests")]

namespace BeagleTerm.Tests;

/// <summary>
/// How many tests run at once: xunit.runner.json's <c>0.5x</c> of the processor count, but never fewer than
/// <see cref="Floor"/>. Every constrained runner sets <c>DOTNET_PROCESSOR_COUNT</c> to the cores it booked (the
/// fleet's CI caps, tman for fleet-run), so a 2-core booking made <c>0.5x</c> ONE thread: the Windows gate on a
/// 2-core runner ran its 12,451 tests one after another (22.2 min against 9.5 on a 4-core one) at 44% CPU. The
/// suite waits far more than it computes, so four threads fit in two cores; local runs on 8+ cores already use
/// four or more. <c>BEAGLE_TEST_MIN_THREADS</c> sets the floor (1 restores the old count, for a diagnosis).
/// </summary>
public static class TestThreads
{
    public const int Floor = 4;
    public const string FloorEnvVar = "BEAGLE_TEST_MIN_THREADS";

    /// <summary>
    /// The thread count to run with. <paramref name="configured"/> is what the runner resolved from its
    /// configuration: null or 0 means xUnit's default (the processor count), -1 means unlimited.
    /// </summary>
    public static int? Resolve(int? configured, int processorCount, string? floorOverride)
    {
        if (configured is -1) return configured;   // unlimited: nothing to raise
        var floor = int.TryParse(floorOverride, out var f) && f > 0 ? f : Floor;
        var effective = configured is > 0 ? configured.Value : processorCount;
        return Math.Max(effective, floor);
    }
}

/// <summary>xUnit's own framework, with <see cref="TestThreads"/> applied to the run's options.</summary>
public sealed class TestThreadFloorFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider,
        IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        private const string MaxThreadsKey = "xunit.execution.MaxParallelThreads";
        private const string DisableParallelizationKey = "xunit.execution.DisableParallelization";

        protected override void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            if (executionOptions.GetValue<bool?>(DisableParallelizationKey) != true)
            {
                var configured = executionOptions.GetValue<int?>(MaxThreadsKey);
                var threads = TestThreads.Resolve(configured, Environment.ProcessorCount,
                    Environment.GetEnvironmentVariable(TestThreads.FloorEnvVar));
                executionOptions.SetValue(MaxThreadsKey, threads);
                DiagnosticMessageSink.OnMessage(new DiagnosticMessage(
                    $"{threads} test threads (configured {configured?.ToString() ?? "default"}, " +
                    $"{Environment.ProcessorCount} processors)"));
            }
            base.RunTestCases(testCases, executionMessageSink, executionOptions);
        }
    }
}
