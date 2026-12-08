using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.Tests.RunspaceHosting;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What a runspace host costs (docs/design/live-upgrade.md §11.10): <c>sm.connect</c> with the runspace
/// built in a host process against the same connect built in the daemon, and a host's memory idle and
/// after real work. Reported, never asserted. "First" numbers are first once per PROCESS for the daemon
/// side, so run each fact on its own:
/// <code>
/// tman testf "FullyQualifiedName~RunspaceHostProbe.Connect_InDaemon"
/// tman testf "FullyQualifiedName~RunspaceHostProbe.Connect_Hosted"
/// tman testf "FullyQualifiedName~RunspaceHostProbe.HostMemory"
/// </code>
/// Each also appends its lines to <c>test-results/pshost/probe.txt</c>.
/// </summary>
[Trait("Category", "Perf")]
[Collection("RunspaceHost")]
public sealed class RunspaceHostProbe(ITestOutputHelper output)
{
    private void Report(string line)
    {
        output.WriteLine(line);
        try
        {
            Directory.CreateDirectory(RunspaceHostTestSetup.Root);
            File.AppendAllText(Path.Combine(RunspaceHostTestSetup.Root, "probe.txt"),
                $"{DateTime.UtcNow:O} {line}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    private static async Task<double> ConnectAsync(BeagleTerm.Pty.Transport.ISessionBridge bridge, string key, string? expectHost)
    {
        var sw = Stopwatch.StartNew();
        var r = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = key })
            .WaitAsync(TimeSpan.FromSeconds(180));
        var ms = sw.Elapsed.TotalMilliseconds;
        Assert.False(r.IsError, r.Error?.Message);
        if (expectHost is not null)
            Assert.Equal(expectHost, r.Result!.Value.TryGetProperty("runspaceHost", out var h) ? h.GetString() : null);
        return ms;
    }

    private static async Task<double> FirstCommandAsync(BeagleTerm.Pty.Transport.ISessionBridge bridge, string smId)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void On(object? s, BeagleTerm.Pty.Transport.WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "sm.complete") done.TrySetResult();
        }
        bridge.NotificationReceived += On;
        try
        {
            var sw = Stopwatch.StartNew();
            var r = await bridge.SendRequestAsync("sm.exec", new { sessionManagerId = smId, sessionId = smId, command = "Get-Location", bashMode = false });
            Assert.False(r.IsError, r.Error?.Message);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(120));
            return sw.Elapsed.TotalMilliseconds;
        }
        finally { bridge.NotificationReceived -= On; }
    }

    [Fact]
    public async Task Connect_InDaemon()
    {
        RunspaceHostLauncher.Configure(null);
        var (server, bridge) = await Integration.InProcessSessionServer.CreateAsync();
        await using var _ = server;
        var cold = await ConnectAsync(bridge, "probe-d-0", null);
        var warm = new List<double>();
        for (var i = 1; i <= 3; i++) warm.Add(await ConnectAsync(bridge, $"probe-d-{i}", null));
        Report($"in-daemon sm.connect: first {cold:0}ms, then {string.Join(", ", warm.Select(w => $"{w:0}"))}ms (no spare)");
    }

    [Fact]
    public async Task Connect_Hosted()
    {
        var options = RunspaceHostTestSetup.Options();
        var launcher = new RunspaceHostLauncher(options);
        var sw = Stopwatch.StartNew();
        var copyExisted = Directory.Exists(options.InstallRoot)
            && Directory.EnumerateDirectories(options.InstallRoot).Any(d => File.Exists(Path.Combine(d, "BeagleTerm.SessionServer.dll")));
        var copy = launcher.EnsureInstalled();
        var copyMs = sw.Elapsed.TotalMilliseconds;
        RunspaceHostLauncher.Configure(launcher);
        try
        {
            var (server, bridge) = await Integration.InProcessSessionServer.CreateAsync();
            await using var _ = server;
            var connects = new List<double>();
            var firsts = new List<double>();
            // Each connect starts a host process of its own (no spare pool in phase A), so every one is
            // a cold one; the first also pays this test process's own first sm.connect.
            for (var i = 1; i <= 5; i++)
            {
                var key = $"probe-h-m{i}";
                var t = Stopwatch.StartNew();
                var r = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = key })
                    .WaitAsync(TimeSpan.FromSeconds(180));
                connects.Add(t.Elapsed.TotalMilliseconds);
                Assert.False(r.IsError, r.Error?.Message);
                Assert.Equal("process", r.Result!.Value.GetProperty("runspaceHost").GetString());
                firsts.Add(await FirstCommandAsync(bridge, r.Result.Value.GetProperty("sessionManagerId").GetString()!));
            }
            var size = Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            Report($"hosted: copy {(copyExisted ? "already installed" : "installed")} in {copyMs:0}ms ({size / (1024 * 1024)} MB); " +
                $"sm.connect (cold host each) {string.Join(", ", connects.Select(c => $"{c:0}"))}ms; " +
                $"first command {string.Join(", ", firsts.Select(f => $"{f:0}"))}ms; cores {Environment.ProcessorCount}");
        }
        finally { RunspaceHostLauncher.Configure(null); }
    }

    private static (long Rss, long Private) Memory(int pid)
    {
        if (!OperatingSystem.IsLinux())
        {
            using var p = Process.GetProcessById(pid);
            p.Refresh();
            return (p.WorkingSet64, p.PrivateMemorySize64);
        }
        long rss = 0, priv = 0;
        foreach (var line in File.ReadLines($"/proc/{pid}/status"))
        {
            static long Kb(string l) => long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
            if (line.StartsWith("VmRSS:")) rss = Kb(line);
            if (line.StartsWith("RssAnon:")) priv = Kb(line);
        }
        return (rss, priv);
    }

    [Fact]
    public async Task HostMemory()
    {
        var launcher = new RunspaceHostLauncher(RunspaceHostTestSetup.Options());
        var hosted = await launcher.LaunchAsync(new BeagleTerm.SessionServer.SpareHostSpec(null, null), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(180));
        var sm = new BeagleTerm.SessionServer.SessionManagerInstance(hosted.SessionId, "probe", hosted);
        try
        {
            await Task.Delay(3000); // the completion warm-up and the post-build trim
            var idle = Memory(hosted.HostPid);
            var src = Path.Combine(Path.GetDirectoryName(RunspaceHostTestSetup.Root)!, "..", "src");
            var rows = 0;
            await sm.ExecuteAsync($"Get-ChildItem -Recurse -File '{Path.GetFullPath(src)}' | Select-Object Name, Length, LastWriteTime",
                _ => { }, _ => Interlocked.Increment(ref rows), _ => { }).WaitAsync(TimeSpan.FromSeconds(300));
            await Task.Delay(1000);
            var busy = Memory(hosted.HostPid);
            static string Mb(long b) => $"{b / (1024.0 * 1024):0}";
            Report($"host memory: idle RSS {Mb(idle.Rss)} MB (anon {Mb(idle.Private)} MB); after Get-ChildItem -Recurse of src ({rows} rows) " +
                $"RSS {Mb(busy.Rss)} MB (anon {Mb(busy.Private)} MB)");
        }
        finally
        {
            await sm.StopAsync(CancellationToken.None);
            sm.Dispose();
        }
    }
}
