using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A time limit that REPORTS when it is exceeded and never fails the test. A test passes on its
/// outcome alone. How long the outcome took is a measurement, and a measurement over its budget is
/// a lead for optimization, not a verdict: one overrun on one run is usually a loaded machine.
/// Repetition across runs and machines is what separates slow code from a busy machine, so every
/// overrun is appended to <c>test-results/perf-budgets.jsonl</c> (gitignored) with the commit, the
/// machine, its CPU count and load. <c>scripts/perf-budgets.ps1</c> ranks them (<c>tman timings</c>
/// shows the ranking) and, in CI, prints each as a GitHub <c>::warning::</c> annotation.
///
/// <para><c>BEAGLE_PERF_BUDGET_FILE</c> names another file, or <c>off</c>. Recording never throws:
/// a full disk or a locked file must not fail a test the budget was never allowed to fail.</para>
/// </summary>
internal static class PerfBudget
{
    private static readonly object WriteLock = new();
    private static readonly Lazy<string?> RecordPath = new(ResolveRecordPath);
    private static readonly Lazy<string?> Commit = new(ResolveCommit);

    /// <summary>
    /// Records <paramref name="measured"/> against <paramref name="budget"/> when it is over, and
    /// returns whether it was within budget. Informational: never assert on the result.
    /// </summary>
    public static bool Check(string name, TimeSpan measured, TimeSpan budget,
        [CallerFilePath] string file = "", [CallerMemberName] string member = "")
    {
        if (measured <= budget) return true;
        Record(name, measured, budget, file, member);
        return false;
    }

    /// <summary>Times <paramref name="action"/> against <paramref name="budget"/> and returns its result.</summary>
    public static async Task<T> MeasureAsync<T>(string name, TimeSpan budget, Func<Task<T>> action,
        [CallerFilePath] string file = "", [CallerMemberName] string member = "")
    {
        var sw = Stopwatch.StartNew();
        var result = await action();
        Check(name, sw.Elapsed, budget, file, member);
        return result;
    }

    /// <summary>Times <paramref name="action"/> against <paramref name="budget"/>.</summary>
    public static async Task MeasureAsync(string name, TimeSpan budget, Func<Task> action,
        [CallerFilePath] string file = "", [CallerMemberName] string member = "")
    {
        var sw = Stopwatch.StartNew();
        await action();
        Check(name, sw.Elapsed, budget, file, member);
    }

    private static void Record(string name, TimeSpan measured, TimeSpan budget, string file, string member)
    {
        try
        {
            // CallerFilePath is the BUILD machine's path; only the file name is portable.
            var cls = Path.GetFileNameWithoutExtension(file.Replace('\\', '/').Split('/')[^1]);
            var test = $"{cls}.{member}";
            var line = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["at"] = DateTimeOffset.UtcNow.ToString("o"),
                ["runner"] = "dotnet",
                ["test"] = test,
                ["budget"] = name,
                ["budgetMs"] = Math.Round(budget.TotalMilliseconds, 1),
                ["measuredMs"] = Math.Round(measured.TotalMilliseconds, 1),
                ["ratio"] = budget > TimeSpan.Zero ? Math.Round(measured / budget, 2) : null,
                ["commit"] = Commit.Value,
                ["runId"] = Environment.GetEnvironmentVariable("BEAGLE_TEST_RUN_ID"),
                ["machine"] = Environment.MachineName,
                ["cpus"] = Environment.ProcessorCount,
                ["load1"] = LoadAverage(),
                ["ci"] = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
            });

            var path = RecordPath.Value;
            if (path is null) return;
            lock (WriteLock)
            {
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.AppendAllText(path, line + "\n");
                        return;
                    }
                    catch (IOException) { Thread.Sleep(20); } // another process appending: retry briefly
                }
            }
        }
        catch
        {
            // Never fail a test over its budget record.
        }
    }

    private static double? LoadAverage()
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return null;
            var first = File.ReadAllText("/proc/loadavg").Split(' ')[0];
            return double.TryParse(first, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        catch { return null; }
    }

    private static string? ResolveRecordPath()
    {
        var configured = Environment.GetEnvironmentVariable("BEAGLE_PERF_BUDGET_FILE");
        if (string.Equals(configured, "off", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var root = RepoRoot();
        return root is null ? null : Path.Combine(root, "test-results", "perf-budgets.jsonl");
    }

    private static string? RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) return dir.FullName;
        return null;
    }

    private static string? ResolveCommit()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("GITHUB_SHA");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            var root = RepoRoot();
            if (root is null) return null;
            var gitDir = Path.Combine(root, ".git");
            if (File.Exists(gitDir)) // a worktree: ".git" is a file naming the real directory
            {
                var pointer = File.ReadAllText(gitDir).Trim();
                if (!pointer.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
                gitDir = Path.GetFullPath(pointer["gitdir:".Length..].Trim(), root);
            }
            var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
            if (!head.StartsWith("ref:", StringComparison.Ordinal)) return head;
            var refName = head["ref:".Length..].Trim();
            // A worktree's branch refs live in the common directory.
            var commonFile = Path.Combine(gitDir, "commondir");
            var common = File.Exists(commonFile)
                ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir)
                : gitDir;
            foreach (var dir in new[] { gitDir, common })
            {
                var loose = Path.Combine(dir, refName.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(loose)) return File.ReadAllText(loose).Trim();
            }
            var packed = Path.Combine(common, "packed-refs");
            if (File.Exists(packed))
                foreach (var l in File.ReadLines(packed))
                    if (l.EndsWith(" " + refName, StringComparison.Ordinal)) return l[..l.IndexOf(' ')];
            return null;
        }
        catch { return null; }
    }
}
