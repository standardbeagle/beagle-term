using System.Diagnostics;
using BeagleTerm.PowerShell;
using Xunit;
using Xunit.Abstractions;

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
