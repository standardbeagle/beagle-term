using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Whole-heap measurements: nothing else may allocate while one runs, so the collection is serial.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HeapMeasurementCollection
{
    public const string Name = "HeapMeasurement";
}

/// <summary>
/// Calibrates <see cref="ConsoleHistoryBudget"/>'s byte model against what a timeline really
/// retains: a timeline is filled (with a budget large enough that nothing is evicted), the heap is
/// measured before and after with a full collection, and the timeline's own accounting
/// (<see cref="ConsoleProcess.HistoryBytes"/>) must land near the measured growth. The pre-change
/// charge — characters plus 160 a entry, still computable as <c>Estimate + 160</c> because the
/// character measure is unchanged — is checked to be the undercount it was.
///
/// <para>
/// Two timelines: terminal text (the common case), and real <c>Get-ChildItem</c> rows converted by
/// the engine (the object-heavy case). The numbers go to <c>BEAGLE_ALLOC_REPORT</c> when it names
/// a file.
/// </para>
/// </summary>
// A measurement probe, not a gate test: a process-wide heap delta for the same text timeline
// moved 5.35 MB -> 4.26 MB between two runs under load. The byte model itself is pinned exactly,
// and deterministically, in ConsoleProcessTests. Run with `tman testf "Category=Perf"`.
[Trait("Category", "Perf")]
[Collection(HeapMeasurementCollection.Name)]
public sealed class ConsoleHistoryMemoryProbe : IClassFixture<ObjectConversionRunspace>
{
    private const int OldEntryOverhead = 160;

    // An execution's id is one string shared by all its entries, as on the live path; made before
    // any measurement so it is not counted as the timeline's.
    private static readonly string[] Execs = Enumerable.Range(0, 1000).Select(n => Guid.NewGuid().ToString()).ToArray();
    private readonly ObjectConversionRunspace _rs;

    public ConsoleHistoryMemoryProbe(ObjectConversionRunspace rs) => _rs = rs;

    [Fact]
    public void TextTimeline_IsChargedWhatItRetains()
    {
        // Under the timeline's 10,000-entry count cap, so nothing is evicted.
        var (measured, charged, old) = Fill(9_000, i => i % 50 == 0
            ? ($"command {i}", null)
            : ($"{i:D6} " + new string((char)('a' + i % 26), 193), Execs[i / 50]));

        Report("text 9000 x 200 chars", measured, charged, old);
        AssertHonest(measured, charged, old);
    }

    [Fact]
    public void ObjectTimeline_OfRealFileRows_IsChargedWhatItRetains()
    {
        var paths = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var path = Path.Combine(_rs.Dir, $"file-{i:D2}.log");
            File.WriteAllText(path, new string('z', i * 37));
            paths.Add(path);
        }

        // A FileInfo per row, built and dropped inside the measurement, over a path string of its
        // own: a listing's FileInfo caches its name and full path, and a row keeps those strings
        // alive after the FileInfo is gone. Converting one object 100 times would share them and
        // measure less than a real listing retains.
        var (measured, charged, old) = _rs.OnRunspaceThread(() => Fill(2_000, i =>
        {
            var file = System.Management.Automation.PSObject.AsPSObject(new FileInfo(new string(paths[i % paths.Count])));
            return ((object?)PowerShellExecutionEngine.ConvertToObjectData(file, [])
                ?? throw new InvalidOperationException("a FileInfo did not convert"), Execs[i / 100]);
        }));

        Report("FileInfo rows 2000", measured, charged, old);
        AssertHonest(measured, charged, old);
    }

    private static (long Measured, long Charged, long Old) Fill(int entries, Func<int, (object? Data, string? Exec)> make)
    {
        // Warm the paths (JIT, statics, the converter's buffers) outside the measurement.
        var warm = new ConsoleProcess("probe-warm", maxHistoryBytes: 1L << 40);
        for (var i = 0; i < 50; i++) { var (d, x) = make(i); warm.AppendOutput(d, x); }
        GC.KeepAlive(warm);

        var before = GC.GetTotalMemory(forceFullCollection: true);
        var console = new ConsoleProcess("probe", maxHistoryBytes: 1L << 40);
        long old = 0;
        for (var i = 0; i < entries; i++)
        {
            var (data, exec) = make(i);
            console.AppendOutput(data, exec);
            old += ConsoleHistoryBudget.Estimate(data) + OldEntryOverhead;
        }
        var after = GC.GetTotalMemory(forceFullCollection: true);

        Assert.Equal(entries, console.HistoryCount);
        Assert.Equal(0, console.EvictedThroughSeq);
        var measured = after - before;
        var charged = console.HistoryBytes;
        GC.KeepAlive(console);
        return (measured, charged, old);
    }

    private static void AssertHonest(long measured, long charged, long old)
    {
        Assert.True(measured > 0, $"measured {measured}");
        var ratio = (double)charged / measured;
        Assert.True(ratio is > 0.75 and < 1.35,
            $"charged {charged} for {measured} retained (ratio {ratio:F2}); the model is off");
        Assert.True(old < measured,
            $"the pre-change charge {old} was not an undercount of {measured}");
    }

    private static void Report(string what, long measured, long charged, long old)
    {
        if (Environment.GetEnvironmentVariable("BEAGLE_ALLOC_REPORT") is { Length: > 0 } report)
            File.AppendAllText(report,
                $"history {what}: retained={measured} charged-now={charged} ({(double)charged / measured:F2}x) " +
                $"charged-before={old} ({(double)old / measured:F2}x){Environment.NewLine}");
    }
}
