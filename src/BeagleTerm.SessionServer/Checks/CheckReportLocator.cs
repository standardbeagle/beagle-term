namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// Where a finished run's structured report is, when it wrote one: named on its command line
/// (<c>--logger trx;LogFileName=x.trx</c>, <c>--junitxml=x.xml</c>, <c>--outputFile x.json</c>,
/// <c>-o out.json</c> with a JSON formatter), or the repository's own runner's convention (tman writes
/// <c>test-results/runs/&lt;runId&gt;.{trx,vitest.json}</c>). Only files written since the run started
/// count — an old report is somebody else's answer.
///
/// <para>
/// Relative names resolve against the run's cwd. Nothing here opens a file; it names candidates, and
/// <see cref="CheckReportParser"/> reads them with its own caps.
/// </para>
/// </summary>
internal static class CheckReportLocator
{
    private const int MaxCandidates = 8;

    public static IReadOnlyList<string> Candidates(CheckRun run, DateTime notBeforeUtc)
    {
        var found = new List<string>();
        var cwd = run.Cwd;
        var args = run.Argv?.Skip(1).ToList() ?? [];

        for (var i = 0; i < args.Count && found.Count < MaxCandidates; i++)
        {
            var a = args[i];
            string? value = null;
            string? Next() => i + 1 < args.Count ? args[i + 1] : null;

            if (a.StartsWith("--junitxml=", StringComparison.Ordinal)) value = a["--junitxml=".Length..];
            else if (a == "--junitxml") value = Next();
            else if (a.StartsWith("--outputFile=", StringComparison.Ordinal)) value = a["--outputFile=".Length..];
            else if (a.StartsWith("--outputFile.", StringComparison.Ordinal) && a.Contains('=')) value = a[(a.IndexOf('=') + 1)..];
            else if (a == "--outputFile" || a == "--output-file") value = Next();
            else if (a.StartsWith("--output-file=", StringComparison.Ordinal)) value = a["--output-file=".Length..];
            else if ((a == "-o") && args.Any(x => x is "json" or "-f=json" or "--format=json") ) value = Next();
            else if ((a == "--logger" || a == "-l") && Next() is { } logger) value = TrxName(logger, args);
            else if (a.StartsWith("--logger:", StringComparison.Ordinal)) value = TrxName(a["--logger:".Length..], args);

            if (value is { Length: > 0 } && Resolve(cwd, value) is { } path) found.Add(path);
        }

        // tman's convention: the newest run report under the repository's test-results/runs.
        if (run.Tool is "tman" or "vitest" or "svelte-check" && (run.RepoRoot ?? cwd) is { } root)
            found.AddRange(NewestIn(Path.Combine(root, "test-results", "runs"), notBeforeUtc, "*.trx", "*.vitest.json"));

        return found.Where(p => IsFresh(p, notBeforeUtc)).Distinct().Take(MaxCandidates).ToList();
    }

    /// <summary><c>trx;LogFileName=x.trx</c> with <c>--results-directory d</c> → <c>d/x.trx</c>.</summary>
    private static string? TrxName(string logger, List<string> args)
    {
        if (!logger.StartsWith("trx", StringComparison.OrdinalIgnoreCase)) return null;
        var marker = logger.IndexOf("LogFileName=", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;
        var name = logger[(marker + "LogFileName=".Length)..];
        var semi = name.IndexOf(';');
        if (semi >= 0) name = name[..semi];
        if (Path.IsPathRooted(name)) return name;
        var dirIdx = args.FindIndex(x => x is "--results-directory" or "-r");
        var dir = dirIdx >= 0 && dirIdx + 1 < args.Count ? args[dirIdx + 1] : "TestResults";
        return Path.Combine(dir, name);
    }

    private static string? Resolve(string? cwd, string value)
    {
        try
        {
            if (Path.IsPathRooted(value)) return Path.GetFullPath(value);
            return cwd is null ? null : Path.GetFullPath(Path.Combine(cwd, value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static IEnumerable<string> NewestIn(string dir, DateTime notBeforeUtc, params string[] patterns)
    {
        try
        {
            if (!Directory.Exists(dir)) return [];
            return patterns
                .Select(p => new DirectoryInfo(dir).EnumerateFiles(p).Where(f => f.LastWriteTimeUtc >= notBeforeUtc)
                    .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault())
                .Where(f => f is not null)
                .Select(f => f!.FullName)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsFresh(string path, DateTime notBeforeUtc)
    {
        try
        {
            var info = new FileInfo(path);
            // A second's slack: filesystem timestamps can be coarser than the clock that stamped the start.
            return info.Exists && info.LastWriteTimeUtc >= notBeforeUtc.AddSeconds(-1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
