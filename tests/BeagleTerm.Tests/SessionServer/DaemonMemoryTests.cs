using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The readiness half of <c>health</c>. It used to open a full default runspace whenever a 5s
/// cache expired, and the GUI's watchdog asks every 5s, so an idle daemon built throwaway
/// runspaces continuously. Recent evidence now answers; a real probe still runs without it.
/// Driven through a fake clock, fake evidence and a fake probe, so nothing here depends on what
/// the rest of the suite's PowerShell hosts are doing to the process-wide evidence.
/// </summary>
public class ReadinessProbeTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class Rig
    {
        public long Now = 10_000_000;
        public long Evidence;
        public long Construction;
        public int Runs;
        public (string, string?) Result = ("ok", null);
        public Func<(string, string?)>? Body;
        public ReadinessProbe Probe { get; }

        public Rig()
        {
            Probe = new ReadinessProbe(
                () => { Interlocked.Increment(ref Runs); return Body?.Invoke() ?? Result; },
                () => Now, () => Evidence, () => Construction);
        }

        public async Task<(string Status, string? Reason)> CheckAndSettleAsync()
        {
            var answer = Probe.Check();
            if (Probe.InFlightForTest is { } inFlight) await inFlight.WaitAsync(Bound);
            return answer;
        }
    }

    [Fact]
    public void FreshEvidence_AnswersOk_WithoutOpeningARunspace()
    {
        var rig = new Rig { Evidence = 10_000_000 - 1_000 };

        Assert.Equal(("ok", (string?)null), rig.Probe.Check());
        Assert.Equal(("ok", (string?)null), rig.Probe.Check());

        Assert.Equal(0, rig.Probe.ProbesStarted);
        Assert.Equal(0, rig.Runs);
    }

    [Fact]
    public async Task NoEvidence_RunsARealProbe_AndCachesItsOkForTheTtl()
    {
        var rig = new Rig();

        await rig.CheckAndSettleAsync();
        Assert.Equal(1, rig.Runs);

        rig.Now += (long)ReadinessProbe.OkTtl.TotalMilliseconds - 1_000;
        Assert.Equal("ok", rig.Probe.Check().Status);
        Assert.Equal(1, rig.Probe.ProbesStarted);

        rig.Now += 2_000;
        await rig.CheckAndSettleAsync();
        Assert.Equal(2, rig.Runs);
    }

    [Fact]
    public async Task StaleEvidence_RunsARealProbe()
    {
        var rig = new Rig { Evidence = 10_000_000 - (long)ReadinessProbe.OkTtl.TotalMilliseconds - 1 };

        await rig.CheckAndSettleAsync();

        Assert.Equal(1, rig.Runs);
    }

    /// <summary>A wedged PowerShell produces no evidence, so it is still found.</summary>
    [Fact]
    public async Task FailedProbe_IsReportedDegraded_AndRetriedAfterTheShortTtl()
    {
        var rig = new Rig { Result = ("degraded", "Runspace creation failed") };

        await rig.CheckAndSettleAsync();
        Assert.Equal(("degraded", (string?)"Runspace creation failed"), rig.Probe.Check());
        Assert.Equal(1, rig.Runs);

        rig.Now += (long)ReadinessProbe.DegradedTtl.TotalMilliseconds + 1;
        rig.Result = ("ok", null);
        await rig.CheckAndSettleAsync();
        Assert.Equal(2, rig.Runs);
        Assert.Equal("ok", rig.Probe.Check().Status);
    }

    [Fact]
    public async Task EvidenceOlderThanAFailedProbe_DoesNotHideTheFailure()
    {
        var rig = new Rig { Evidence = 10_000_000 - 1_000, Result = ("degraded", "Runspace creation failed") };
        // Fresh evidence answers without probing; let it age past the TTL so a probe runs and fails.
        rig.Now += (long)ReadinessProbe.OkTtl.TotalMilliseconds;
        await rig.CheckAndSettleAsync();
        Assert.Equal(1, rig.Runs);

        // Evidence from before the failure: still degraded.
        rig.Evidence = rig.Now - 10;
        Assert.Equal("degraded", rig.Probe.Check().Status);

        // A host built AFTER the failure is the recovery.
        rig.Now += 100;
        rig.Evidence = rig.Now;
        rig.Construction = rig.Now;
        Assert.Equal("ok", rig.Probe.Check().Status);
        Assert.Equal(1, rig.Runs);
    }

    /// <summary>
    /// A pipeline finishing in a session built before the failure is not recovery: it says nothing
    /// about building a new one. It used to clear a degraded result, so while open sessions kept
    /// running commands, a daemon that could not build sessions answered "ok" indefinitely.
    /// </summary>
    [Fact]
    public async Task PipelinesInOldSessions_DoNotClearAFailedProbe()
    {
        var rig = new Rig { Result = ("degraded", "Runspace creation failed") };
        await rig.CheckAndSettleAsync();
        Assert.Equal(1, rig.Runs);

        rig.Now += 100;
        rig.Evidence = rig.Now;   // a command completed in an existing session
        Assert.Equal("degraded", rig.Probe.Check().Status);

        // Past the short TTL it probes again rather than trusting that evidence.
        rig.Now += (long)ReadinessProbe.DegradedTtl.TotalMilliseconds + 1;
        rig.Evidence = rig.Now;
        await rig.CheckAndSettleAsync();
        Assert.Equal(2, rig.Runs);
        Assert.Equal("degraded", rig.Probe.Check().Status);
    }

    [Fact]
    public async Task ThrowingProbe_IsDegraded_NeverAnException()
    {
        var rig = new Rig { Body = () => throw new InvalidOperationException("boom") };

        await rig.CheckAndSettleAsync();

        Assert.Equal("degraded", rig.Probe.Check().Status);
    }

    /// <summary>No caller ever waits on a probe: a host build can hold the gate for seconds.</summary>
    [Fact]
    public async Task ProbeInFlight_AnswersAtOnce_AndStartsOnlyOne()
    {
        using var release = new ManualResetEventSlim();
        var rig = new Rig();
        (bool Pool, bool Background)? thread = null;
        rig.Body = () => { thread = (Thread.CurrentThread.IsThreadPoolThread, Thread.CurrentThread.IsBackground); release.Wait(Bound); return ("ok", null); };
        try
        {
            for (var i = 0; i < 20; i++) Assert.Equal("ok", rig.Probe.Check().Status);
            Assert.Equal(1, rig.Probe.ProbesStarted);
        }
        finally
        {
            release.Set();
        }
        await rig.Probe.InFlightForTest!.WaitAsync(Bound);
        // Its own thread, not one of the pool's: on two cores the pool has two (SessionBuildQueue).
        Assert.Equal((false, true), thread);
    }

    /// <summary>A probe the system refuses a thread is a failed one: said, and kept for its short time.</summary>
    [Fact]
    public void AProbeRefusedItsThread_IsDegraded_AndTriedAgainOnlyAfterTheTtl()
    {
        long now = 10_000_000;
        var probe = new ReadinessProbe(() => ("ok", null), () => now, () => 0, () => 0,
            _ => Task.FromException<(string Status, string? Reason)>(new OutOfMemoryException("no thread")));

        Assert.Equal("degraded", probe.Check().Status);
        Assert.Equal("degraded", probe.Check().Status);
        Assert.Equal(1, probe.ProbesStarted);

        now += (long)ReadinessProbe.DegradedTtl.TotalMilliseconds + 1;
        Assert.Equal("degraded", probe.Check().Status);
        Assert.Equal(2, probe.ProbesStarted);
    }

    /// <summary>The daemon's real probe, minimal runspace and all, still answers.</summary>
    [Fact]
    public async Task DefaultProbe_OnAHealthySystem_IsOk()
    {
        var probe = ReadinessProbe.CreateDefault();
        probe.Check();
        if (probe.InFlightForTest is { } inFlight) await inFlight.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(("ok", (string?)null), probe.Check());
    }
}

/// <summary>The <c>memory</c> object of <c>health</c>, and the live-host count behind it.</summary>
public class HealthMemoryTests
{
    [Fact]
    public void Memory_ReportsRuntimeFigures_UnderTheirWireNames()
    {
        var json = JsonSerializer.SerializeToElement(HealthResources.Memory());

        foreach (var name in new[] { "workingSetBytes", "totalManagedBytes", "heapSizeBytes",
                     "committedBytes", "fragmentedBytes", "promotedBytes", "gen2Collections", "liveHosts", "trims" })
        {
            Assert.True(json.TryGetProperty(name, out var value), $"memory.{name} missing: {json}");
            Assert.True(value.GetInt64() >= 0, $"memory.{name} negative: {json}");
        }
        Assert.True(json.GetProperty("workingSetBytes").GetInt64() > 0);
        Assert.True(json.GetProperty("totalManagedBytes").GetInt64() > 0);
    }

    /// <summary>
    /// Counted once constructed, and a constructed host is readiness evidence. The count is
    /// process-wide and other tests build hosts in parallel, so only what this host alone
    /// guarantees is asserted.
    /// </summary>
    [Fact]
    public void ConstructedHost_IsCounted_AndIsReadinessEvidence()
    {
        var before = Environment.TickCount64;
        var host = new PowerShellHost("health-memory-test", noPsBashProfile: true);
        try
        {
            Assert.True(PowerShellActivity.LiveHosts >= 1);
            Assert.True(PowerShellActivity.LastEvidenceTicks >= before);
        }
        finally
        {
            host.Dispose();
            host.Dispose(); // a second Dispose must not decrement again (or throw)
        }
        Assert.True(PowerShellActivity.LiveHosts >= 0);
    }
}

/// <summary>
/// The compact-and-trim helper must be safe to call anywhere it runs — on Windows and macOS there
/// is no malloc_trim, and on musl none either — and must rate-limit itself.
/// </summary>
public class MemoryTrimTests
{
    [Fact]
    public void TryRunNow_NeverThrows_AndRateLimitsItself()
    {
        MemoryTrim.ResetRateLimitForTest();
        var completed = MemoryTrim.Completed;

        // Enabled unless BEAGLE_MEMORY_TRIM=off is in this process's environment.
        if (!MemoryTrim.Enabled) return;

        // Another test (or a scheduled trim) may hold the run flag for a moment: allow a retry.
        var ran = MemoryTrim.TryRunNow("test");
        if (!ran) { MemoryTrim.ResetRateLimitForTest(); ran = MemoryTrim.TryRunNow("test"); }

        Assert.True(ran);
        Assert.True(MemoryTrim.Completed > completed);
        Assert.False(MemoryTrim.TryRunNow("test, again at once"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData(" OFF ", false)]
    public void Switch_OnlyOffDisables(string? value, bool enabled) =>
        Assert.Equal(enabled, MemoryTrim.IsEnabled(value));
}

/// <summary>The idle hook: a trim once no client has been attached for the quiet period.</summary>
public class IdleMemoryTrimmerTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    [Fact]
    public async Task BecameIdle_TrimsAfterTheQuietPeriod()
    {
        var fired = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var trimmer = new IdleMemoryTrimmer(() => true, r => fired.TrySetResult(r), Quiet);

        trimmer.BecameIdle();

        Assert.Contains("no clients", await fired.Task.WaitAsync(Bound));
    }

    [Fact]
    public async Task AClientAttaching_CallsItOff()
    {
        var calls = 0;
        using var trimmer = new IdleMemoryTrimmer(() => true, _ => Interlocked.Increment(ref calls), Quiet);

        trimmer.BecameIdle();
        trimmer.Active();
        await Task.Delay(Quiet * 6);

        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task NotIdleWhenItFires_DoesNotTrim()
    {
        var checkedIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var trimmer = new IdleMemoryTrimmer(
            () => { checkedIdle.TrySetResult(); return false; }, _ => Interlocked.Increment(ref calls), Quiet);

        trimmer.BecameIdle();
        await checkedIdle.Task.WaitAsync(Bound);

        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Disposed_NeverFires()
    {
        var calls = 0;
        var trimmer = new IdleMemoryTrimmer(() => true, _ => Interlocked.Increment(ref calls), Quiet);

        trimmer.BecameIdle();
        trimmer.Dispose();
        await Task.Delay(Quiet * 6);

        Assert.Equal(0, Volatile.Read(ref calls));
    }
}

/// <summary>
/// An <c>--attach</c> relay is a byte pump, one per WSL/SSH bridge for as long as it lives; it
/// must not pay for the PowerShell SDK. Program.cs is top-level statements, so this reads its
/// source: nothing before the mode switch, and nothing in the relay mode, names PowerShell, and
/// every mode that hosts the SDK configures it first.
/// </summary>
public class SessionServerProgramModeTests
{
    private static string ProgramSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "BeagleTerm.SessionServer", "Program.cs"));
    }

    private static string Body(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[(open + 1)..i];
        }
        throw new InvalidOperationException($"unbalanced body for {signature}");
    }

    private static string StripComments(string code) =>
        string.Join('\n', code.Split('\n').Select(l => l.Contains("//") ? l[..l.IndexOf("//", StringComparison.Ordinal)] : l));

    [Fact]
    public void TopLevel_AndAttachMode_NeverTouchPowerShell()
    {
        var source = ProgramSource();
        var topLevel = StripComments(source[..source.IndexOf("static Mode ParseMode", StringComparison.Ordinal)]);
        var attach = StripComments(Body(source, "static async Task<int> RunAttachAsync()"));

        foreach (var code in new[] { topLevel, attach })
        {
            Assert.DoesNotContain("PowerShellHost", code);
            Assert.DoesNotContain("PSHOME", code);
            Assert.DoesNotContain("ConfigurePowerShellSdk", code);
            Assert.DoesNotContain("Warm", code);
        }
    }

    [Theory]
    [InlineData("static async Task<int> RunDaemonAsync(string[] args)")]
    [InlineData("static async Task<int> RunLocalAsync(string[] args)")]
    [InlineData("static async Task<int> RunScriptAsync(string[] args)")]
    public void EveryPowerShellMode_ConfiguresTheSdkFirst(string signature)
    {
        var body = StripComments(Body(ProgramSource(), signature)).TrimStart();
        Assert.StartsWith("ConfigurePowerShellSdk();", body);
    }

    [Fact]
    public void ConfigurePowerShellSdk_SetsPsHomeBeforeTouchingTheHost()
    {
        var body = Body(ProgramSource(), "static void ConfigurePowerShellSdk()");
        var psHome = body.IndexOf("\"PSHOME\", AppContext.BaseDirectory", StringComparison.Ordinal);
        var host = body.IndexOf("PowerShellHost.", StringComparison.Ordinal);
        Assert.True(psHome >= 0 && host > psHome, body);
    }
}
