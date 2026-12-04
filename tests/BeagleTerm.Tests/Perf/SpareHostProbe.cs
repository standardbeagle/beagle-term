using System.Diagnostics;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What the daemon's spare host (<see cref="SpareHostPool{TSpare}"/>) and its completion warm-up
/// (<see cref="PowerShellHost.WarmCompletions"/>) buy. Reported, never asserted — see
/// <see cref="LocalStartupCostProbe"/> for why. Every "first" number is only first once per
/// PROCESS, so run each fact on its own:
/// <code>
/// tman testf "FullyQualifiedName~SpareHostProbe.SecondConnect"
/// tman testf "FullyQualifiedName~SpareHostProbe.FirstCompletion_Cold"
/// tman testf "FullyQualifiedName~SpareHostProbe.FirstCompletion_AfterWarmup"
/// </code>
/// (add <c>-l "console;verbosity=detailed"</c> through the runner, or read the TRX, for the lines.)
/// </summary>
[Trait("Category", "Perf")]
[Collection("ProcessEnvironment")] // sets PSHOME
public class SpareHostProbe
{
    private readonly ITestOutputHelper _out;

    public SpareHostProbe(ITestOutputHelper output)
    {
        _out = output;
        Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);
    }

    /// <summary>
    /// The time <c>sm.connect</c> takes for a NEW manager after one already exists, with and
    /// without a spare. One warm-up connect first, so neither side pays the process-cold cost.
    /// </summary>
    [Fact]
    public async Task SecondConnect_WithAndWithoutSpare()
    {
        var (server, bridge) = await BeagleTerm.Tests.Integration.InProcessSessionServer.CreateAsync();
        await using var _ = server;

        async Task<double> ConnectAsync(string key)
        {
            var sw = Stopwatch.StartNew();
            var r = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = key })
                .WaitAsync(TimeSpan.FromSeconds(120));
            Assert.False(r.IsError, r.Error?.Message);
            return sw.Elapsed.TotalMilliseconds;
        }

        var cold = await ConnectAsync("probe-cold");
        var without = new List<double>();
        for (var i = 0; i < 3; i++) without.Add(await ConnectAsync($"probe-plain-{i}"));

        using var pool = new SpareHostPool<SpareHost>(SpareHost.Build);
        server.Server.EnableSpareHosts(pool);
        // The first connect with a pool records the spec; the spare is built after it.
        await ConnectAsync("probe-seed");
        var with = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            var deadline = Stopwatch.StartNew();
            while (!pool.Snapshot().Ready && deadline.Elapsed < TestTimeouts.Hang)
                await Task.Delay(50);
            Assert.True(pool.Snapshot().Ready, "spare was never built");
            with.Add(await ConnectAsync($"probe-spare-{i}"));
        }

        Line($"--- sm.connect, new manager  {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---");
        Line($"first in process (cold)        : {cold,8:0} ms");
        Line($"later, building its own host   : {string.Join(", ", without.Select(v => $"{v:0}"))} ms");
        Line($"later, adopting a ready spare  : {string.Join(", ", with.Select(v => $"{v:0}"))} ms");
    }

    /// <summary>The first Tab on a fresh host in a fresh process, as a cold daemon had it.</summary>
    [Fact]
    public void FirstCompletion_Cold()
    {
        using var jobs = new BeagleJobManager();
        var build = Stopwatch.StartNew();
        using var host = SessionManagerInstance.CreateHost(Guid.NewGuid().ToString("N"), jobs, null, null, SessionManagerInstance.NewSessionEnvironment());
        var buildMs = build.ElapsedMilliseconds;

        var (firstMs, firstNative) = Complete(host, "Get-Proc");
        var (secondMs, secondNative) = Complete(host, "Get-Proc");
        var (paramMs, paramNative) = Complete(host, "Get-ChildItem -");

        Line($"--- first completion, cold process  {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---");
        Line($"host build                         : {buildMs,6} ms");
        Line($"'Get-Proc' first                   : {firstMs,6} ms  native={firstNative}");
        Line($"'Get-Proc' second                  : {secondMs,6} ms  native={secondNative}");
        Line($"'Get-ChildItem -' first            : {paramMs,6} ms  native={paramNative}");
    }

    /// <summary>
    /// The same, after the daemon's prewarm host ran <see cref="PowerShellHost.WarmCompletions"/>
    /// and was disposed: what a session built after the prewarm sees on its first Tab — and,
    /// separately, what warming that session's own host (a spare's warm-up) costs and buys.
    /// </summary>
    [Fact]
    public void FirstCompletion_AfterWarmup()
    {
        string warm;
        long prewarmMs;
        using (var prewarmJobs = new BeagleJobManager())
        {
            var sw = Stopwatch.StartNew();
            using var prewarm = new PowerShellHost("prewarm", prewarmJobs,
                converters: BeagleServices.Converters, services: BeagleServices.Registrations);
            prewarmMs = sw.ElapsedMilliseconds;
            warm = prewarm.WarmCompletions(TimeSpan.FromSeconds(60));
        }

        using var jobs = new BeagleJobManager();
        var build = Stopwatch.StartNew();
        using var host = SessionManagerInstance.CreateHost(Guid.NewGuid().ToString("N"), jobs, null, null, SessionManagerInstance.NewSessionEnvironment());
        var buildMs = build.ElapsedMilliseconds;
        var (firstMs, firstNative) = Complete(host, "Get-Proc");
        var (paramMs, paramNative) = Complete(host, "Get-ChildItem -");

        using var jobs2 = new BeagleJobManager();
        using var spare = SessionManagerInstance.CreateHost(Guid.NewGuid().ToString("N"), jobs2, null, null, SessionManagerInstance.NewSessionEnvironment());
        var spareWarm = spare.WarmCompletions(TimeSpan.FromSeconds(60));
        var (spareMs, spareNative) = Complete(spare, "Get-Proc");

        Line($"--- first completion after the prewarm's warm-up  {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---");
        Line($"prewarm host build                 : {prewarmMs,6} ms");
        Line($"prewarm WarmCompletions            : {warm}");
        Line($"session host build                 : {buildMs,6} ms");
        Line($"'Get-Proc' first on session host   : {firstMs,6} ms  native={firstNative}");
        Line($"'Get-ChildItem -' first            : {paramMs,6} ms  native={paramNative}");
        Line($"spare WarmCompletions (2nd host)   : {spareWarm}");
        Line($"'Get-Proc' first on warmed spare   : {spareMs,6} ms  native={spareNative}");
    }

    /// <summary>To the test output and to %TEMP%\beagle-spare-host-probe.txt (a green run's TRX is not kept).</summary>
    private void Line(string text)
    {
        _out.WriteLine(text);
        try { File.AppendAllLines(Path.Combine(Path.GetTempPath(), "beagle-spare-host-probe.txt"), [text]); }
        catch (IOException) { }
    }

    /// <summary>
    /// The daemon's real ordering: the prewarm's completion warm-up runs OUTSIDE the construction
    /// gate at lowest priority, so the first session's host build can overlap it. What that build
    /// costs while the warm-up runs (compare "session host build" in the fact above), and whether
    /// the session's first Tab still gets native completions.
    /// </summary>
    [Fact]
    public void SessionBuild_DuringCompletionWarmup()
    {
        using var prewarmJobs = new BeagleJobManager();
        var sw = Stopwatch.StartNew();
        using var prewarm = new PowerShellHost("prewarm", prewarmJobs,
            converters: BeagleServices.Converters, services: BeagleServices.Registrations);
        var prewarmMs = sw.ElapsedMilliseconds;

        string? warm = null;
        var warmMs = 0L;
        var warmer = new Thread(() =>
        {
            var w = Stopwatch.StartNew();
            warm = prewarm.WarmCompletions(TimeSpan.FromSeconds(60));
            warmMs = w.ElapsedMilliseconds;
        }) { IsBackground = true, Priority = ThreadPriority.Lowest };
        warmer.Start();

        using var jobs = new BeagleJobManager();
        var build = Stopwatch.StartNew();
        using var host = SessionManagerInstance.CreateHost(Guid.NewGuid().ToString("N"), jobs, null, null, SessionManagerInstance.NewSessionEnvironment());
        var buildMs = build.ElapsedMilliseconds;
        Assert.True(warmer.Join(TestTimeouts.Hang), "warm-up never finished");
        var (firstMs, firstNative) = Complete(host, "Get-Proc");

        Line($"--- session build overlapping the prewarm's warm-up  {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---");
        Line($"prewarm host build                 : {prewarmMs,6} ms");
        Line($"session host build (overlapped)    : {buildMs,6} ms");
        Line($"prewarm WarmCompletions            : {warm} (wall {warmMs} ms)");
        Line($"'Get-Proc' first on session host   : {firstMs,6} ms  native={firstNative}");
    }

    private static (long Ms, bool Native) Complete(PowerShellHost host, string input)
    {
        var sw = Stopwatch.StartNew();
        var result = host.GetCompletions(input, input.Length);
        var ms = sw.ElapsedMilliseconds;
        // History completions carry their own kind; anything else came from TabExpansion2.
        var native = result?.Completions.Any(c => c.ResultType is "command" or "parameterName") == true;
        return (ms, native);
    }
}
