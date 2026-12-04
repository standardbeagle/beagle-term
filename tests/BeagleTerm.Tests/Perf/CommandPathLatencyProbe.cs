using System.Diagnostics;
using BeagleTerm.PowerShell;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// Measures the daemon-side costs on the command submit → first output path and on completions,
/// so a change to them is a before/after number rather than a feeling.
///
/// <list type="bullet">
/// <item><b>exec</b> — N sequential trivial <c>ExecuteAsync</c> calls on one host. The floor of
/// this number is the engine's own overhead per command: pipeline creation, completion detection,
/// the cwd refresh. Every queued command pays it before the next one can start.</item>
/// <item><b>completion</b> — N <c>GetCompletions</c> calls for a cmdlet prefix.</item>
/// <item><b>history</b> — <c>ReadHistoryFile(500)</c> over a PSReadLine-shaped file the size of a
/// long-lived real one (1.2 MB, 23k lines): what <c>ps.getHistory</c> paid per call.</item>
/// </list>
///
/// <para>
/// Reported, never asserted (see <see cref="LocalStartupCostProbe"/> for why). Results go to the
/// test output and are appended to <c>test-results/perf/command-path-latency.txt</c>, because a
/// green run's console output is not kept:
/// </para>
/// <code>tman testf "FullyQualifiedName~CommandPathLatencyProbe"</code>
/// </summary>
[Trait("Category", "Perf")]
[Collection("PsRunspaceSerial")]
public class CommandPathLatencyProbe
{
    private const int ExecRuns = 40;
    private const int CompletionRuns = 20;
    private const int HistoryRuns = 10;

    private readonly ITestOutputHelper _out;

    public CommandPathLatencyProbe(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task CommandPath_LatencyReport()
    {
        using var host = new PowerShellHost("LatencyProbe");

        // Warm: the first pipeline on a runspace pays JIT and type-table costs no later one does.
        for (var i = 0; i < 3; i++) await RunTrivialAsync(host);

        var exec = new List<double>();
        for (var i = 0; i < ExecRuns; i++)
        {
            var sw = Stopwatch.StartNew();
            await RunTrivialAsync(host);
            exec.Add(sw.Elapsed.TotalMilliseconds);
        }

        // PTY routing (ps.resolveCommand's work) for commands the fast path cannot classify: an
        // application on PATH, an alias to one, and a name that is nowhere (a full PATH search).
        await host.ExecuteAsync("Set-Alias probe-git git", _ => { }, _ => { }, _ => { });
        var resolveLines = new List<string>();
        foreach (var command in new[] { "git status", "probe-git status", "no-such-tool-xyz --flag" })
        {
            CommandAliasResolver.ResolveForPty(command, host.GetRunspace());
            var samples = new List<double>();
            for (var i = 0; i < CompletionRuns; i++)
            {
                var sw = Stopwatch.StartNew();
                CommandAliasResolver.ResolveForPty(command, host.GetRunspace());
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }
            resolveLines.Add(Line($"resolveForPty '{command}' x{samples.Count}", samples));
        }
        foreach (var l in resolveLines) _out.WriteLine(l);
        AppendToReport(resolveLines);

        host.GetCompletions("Get-Chi", 7);
        var completion = new List<double>();
        for (var i = 0; i < CompletionRuns; i++)
        {
            var sw = Stopwatch.StartNew();
            host.GetCompletions("Get-Chi", 7);
            completion.Add(sw.Elapsed.TotalMilliseconds);
        }

        var historyFile = Path.Combine(Path.GetTempPath(), $"beagle-probe-history-{Guid.NewGuid():N}.txt");
        try
        {
            WriteLargeHistory(historyFile);
            var history = new List<double>();
            for (var i = 0; i < HistoryRuns; i++)
            {
                var sw = Stopwatch.StartNew();
                var entries = PowerShellHost.ReadHistoryFile(maxEntries: 500, historyFilePath: historyFile);
                history.Add(sw.Elapsed.TotalMilliseconds);
                Assert.Equal(500, entries.Count);
            }

            // Uncached: what the first call after any append pays.
            var tail = new List<double>();
            for (var i = 0; i < HistoryRuns; i++)
            {
                var sw = Stopwatch.StartNew();
                HistoryFileReader.ReadTail(historyFile, 500, HistoryFileReader.DefaultChunkBytes, out _);
                tail.Add(sw.Elapsed.TotalMilliseconds);
            }

            Report(exec, completion, history, tail, new FileInfo(historyFile).Length);
        }
        finally
        {
            try { File.Delete(historyFile); } catch { }
        }
    }

    /// <summary>
    /// The same path through an in-process daemon over the bridge: what one <c>sm.exec</c> costs
    /// from request to <c>sm.complete</c>, and what the <c>ps.resolveCommand</c> round trip that
    /// precedes every non-fast-path command adds on top (locally; over SSH add a network RTT).
    /// </summary>
    [Fact]
    public async Task DaemonRoundTrip_LatencyReport()
    {
        var (server, bridge) = await BeagleTerm.Tests.Integration.InProcessSessionServer.CreateAsync();
        await using var _ = server;
        var completes = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Done(string id) => completes.GetOrAdd(id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "sm.complete" && e.Params is { } p
                && p.TryGetProperty("executionId", out var x) && x.GetString() is { } id)
                Done(id).TrySetResult();
        };

        var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "latency-probe" });
        Assert.False(connect.IsError, connect.Error?.Message);
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        async Task ExecAsync(string command)
        {
            var exec = await bridge.SendRequestAsync("sm.exec", new { command, sessionId = smId, bashMode = false });
            Assert.False(exec.IsError, exec.Error?.Message);
            await Done(exec.Result!.Value.GetProperty("executionId").GetString()!).Task.WaitAsync(TestTimeouts.Hang);
        }

        for (var i = 0; i < 3; i++) await ExecAsync("$null");

        var exec = new List<double>();
        for (var i = 0; i < ExecRuns; i++)
        {
            var sw = Stopwatch.StartNew();
            await ExecAsync("$null");
            exec.Add(sw.Elapsed.TotalMilliseconds);
        }

        var resolve = new List<double>();
        for (var i = 0; i < CompletionRuns; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = await bridge.SendRequestAsync("ps.resolveCommand", new { command = "git status", sessionId = smId });
            resolve.Add(sw.Elapsed.TotalMilliseconds);
            Assert.False(r.IsError, r.Error?.Message);
        }

        var lines = new[]
        {
            $"--- daemon round trips  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  ---",
            Line($"sm.exec '$null' -> sm.complete x{exec.Count}", exec),
            Line($"ps.resolveCommand 'git status' x{resolve.Count}", resolve),
        };
        foreach (var l in lines) _out.WriteLine(l);
        AppendToReport(lines);
    }

    /// <summary>
    /// Submit → acknowledged, before and after the routing fold, through an in-process daemon.
    ///
    /// <list type="bullet">
    /// <item><b>before</b> — what the GUI sent for a command the static fast path cannot classify:
    /// <c>ps.resolveCommand</c>, and only once that answered, <c>sm.exec</c>. Two sequential daemon
    /// trips (each one a network RTT on SSH/WSL).</item>
    /// <item><b>after</b> — one <c>sm.execRouted</c>, which routes and queues in the same request.</item>
    /// <item><b>Write-Output 1</b> — statically PowerShell, so the GUI already answered its
    /// resolve inline and the daemon saw one <c>sm.exec</c> before and after. What the fold removes
    /// for it is the frontend↔GUI WebSocket trip of <c>pty:resolveCommand</c>, which this
    /// in-process probe cannot see; the fe.cmd.resolve span measured it in the page.</item>
    /// </list>
    /// </summary>
    [Fact]
    public async Task SubmitRouting_BeforeAfter_LatencyReport()
    {
        var (server, bridge) = await BeagleTerm.Tests.Integration.InProcessSessionServer.CreateAsync();
        await using var _ = server;
        var completes = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Done(string id) => completes.GetOrAdd(id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "sm.complete" && e.Params is { } p
                && p.TryGetProperty("executionId", out var x) && x.GetString() is { } id)
                Done(id).TrySetResult();
        };

        var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "routing-probe" });
        Assert.False(connect.IsError, connect.Error?.Message);
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        async Task<string?> SendAsync(string method, string command)
        {
            var reply = await bridge.SendRequestAsync(method, new { command, sessionId = smId, bashMode = false });
            Assert.False(reply.IsError, reply.Error?.Message);
            return reply.Result!.Value.TryGetProperty("executionId", out var id) ? id.GetString() : null;
        }
        async Task CompleteAsync(string? executionId)
        {
            if (executionId is not null) await Done(executionId).Task.WaitAsync(TestTimeouts.Hang);
        }

        // A user function: not a cmdlet, so only Get-Command in this runspace can classify it.
        await CompleteAsync(await SendAsync("sm.exec", "function probe-fn { 1 }"));

        async Task<List<double>> MeasureAsync(Func<Task<string?>> submit)
        {
            for (var i = 0; i < 3; i++) await CompleteAsync(await submit());
            var samples = new List<double>();
            for (var i = 0; i < ExecRuns; i++)
            {
                var sw = Stopwatch.StartNew();
                var executionId = await submit();
                samples.Add(sw.Elapsed.TotalMilliseconds);
                await CompleteAsync(executionId);
            }
            return samples;
        }

        var fnBefore = await MeasureAsync(async () =>
        {
            await bridge.SendRequestAsync("ps.resolveCommand", new { command = "probe-fn", sessionId = smId });
            return await SendAsync("sm.exec", "probe-fn");
        });
        var fnAfter = await MeasureAsync(() => SendAsync("sm.execRouted", "probe-fn"));
        var ptyBefore = await MeasureAsync(async () =>
        {
            await bridge.SendRequestAsync("ps.resolveCommand", new { command = "htop", sessionId = smId });
            return null;
        });
        var ptyAfter = await MeasureAsync(() => SendAsync("sm.execRouted", "htop"));
        var trivial = await MeasureAsync(() => SendAsync("sm.exec", "Write-Output 1"));

        var lines = new[]
        {
            $"--- submit routing, submit -> ack  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  ---",
            Line($"before 'probe-fn' resolve+exec (2 trips)", fnBefore),
            Line($"after  'probe-fn' execRouted (1 trip)", fnAfter),
            Line($"before 'htop' resolve (1 trip)", ptyBefore),
            Line($"after  'htop' execRouted (1 trip)", ptyAfter),
            Line($"'Write-Output 1' sm.exec (1 trip, both)", trivial),
        };
        foreach (var l in lines) _out.WriteLine(l);
        AppendToReport(lines);
    }

    private static Task RunTrivialAsync(PowerShellHost host)
        => host.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });

    /// <summary>~23k lines / ~1.2 MB, with some multi-line (backtick-continued) entries.</summary>
    private static void WriteLargeHistory(string path)
    {
        using var writer = new StreamWriter(path);
        for (var i = 0; i < 23_000; i++)
        {
            if (i % 500 == 0)
                writer.WriteLine($"foreach ($x in 1..{i}) {{`");
            writer.WriteLine($"Get-ChildItem -Path C:\\src\\project-{i % 97}\\module -Recurse -Filter *.cs | Select-Object -First {i % 13}");
        }
    }

    private void Report(List<double> exec, List<double> completion, List<double> history,
        List<double> tail, long historyBytes)
    {
        var lines = new List<string>
        {
            $"--- command path latency  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  ---",
            Line($"exec trivial x{exec.Count}", exec),
            Line($"completion 'Get-Chi' x{completion.Count}", completion),
            Line($"history read 500 of {historyBytes / 1024} KB x{history.Count}", history),
            Line($"  of which uncached tail read x{tail.Count}", tail),
        };
        foreach (var l in lines) _out.WriteLine(l);
        AppendToReport(lines);
    }

    /// <summary>Appends to <c>test-results/perf/command-path-latency.txt</c> (kept across green runs).</summary>
    internal static void AppendToReport(IEnumerable<string> lines)
    {
        var dir = FindRepoRoot() is { } root ? Path.Combine(root, "test-results", "perf") : null;
        if (dir is null) return;
        Directory.CreateDirectory(dir);
        File.AppendAllLines(Path.Combine(dir, "command-path-latency.txt"), lines);
    }

    private static string Line(string label, List<double> samples)
    {
        var sorted = samples.OrderBy(x => x).ToArray();
        double P(double q) => sorted[Math.Min(sorted.Length - 1, (int)Math.Floor(q * sorted.Length))];
        return $"{label,-40} min {sorted[0],7:F1}  p50 {P(0.5),7:F1}  p90 {P(0.9),7:F1}  max {sorted[^1],7:F1} ms";
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        return null;
    }
}
