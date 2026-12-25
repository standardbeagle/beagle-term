using System.Text.Json;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// The check record on disk (<c>BeagleTermPaths.ChecksPath</c>): the finished runs <see cref="CheckStore"/>
/// holds, so a restarted daemon still knows how the last build went. A record, not a queue — nothing in it
/// is ever re-run.
///
/// <para>
/// Bounded (<see cref="MaxBytes"/>; each run's lists trimmed to <see cref="MaxPersistedDiagnostics"/> /
/// <see cref="MaxPersistedFailedTests"/>, the counts kept whole), staged to a temp file, flushed, and renamed
/// over the old one, so a crash leaves the old record or the new one. A record that would not fit is
/// written smaller (older runs dropped) rather than not at all; a write that fails leaves the old file and
/// removes the temp. A file that cannot be read is logged and treated as empty, and is replaced at the
/// next finish — it holds only what the daemon itself wrote.
/// </para>
/// </summary>
internal sealed class CheckRecordFile(string path)
{
    internal const long MaxBytes = 1024 * 1024;
    internal const int MaxPersistedDiagnostics = 50;
    internal const int MaxPersistedFailedTests = 50;
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Doc(int Version, List<Entry>? Runs);

    private sealed record Entry(
        string? Id, string? Kind, string? Tool, string? Command, List<string>? Argv, string? Cwd, string? RepoRoot,
        string? ProcessId, string? SessionManagerId, DateTime StartedAt, DateTime? EndedAt, string? State, int? ExitCode,
        int Errors, int Warnings, int Passed, int Failed, int Skipped, List<CheckDiagnostic>? Diagnostics,
        List<CheckFailedTest>? FailedTests, string? Source, bool Truncated, string? AdapterError = null, bool Stopped = false);

    private readonly Lock _writeGate = new();
    private DiskSpaceGuard? _space;

    public string Path => path;

    public IReadOnlyList<CheckRun> Load()
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"checks: {path} is over {MaxBytes} bytes; ignored"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            // A record another build wrote in a shape this one does not know is not guessed at.
            if (doc is not null && doc.Version != Version) { ServerLog.Log($"checks: {path} is version {doc.Version}; ignored"); return []; }
            var runs = new List<CheckRun>();
            foreach (var e in doc?.Runs ?? [])
            {
                if (e.Id is not { Length: > 0 and <= 64 } || !CheckKinds.IsValid(e.Kind) || !CheckStates.IsTerminal(e.State)
                    || CheckLimits.Clip(e.Tool, CheckLimits.MaxToolChars) is not { } tool) continue;
                runs.Add(new CheckRun
                {
                    Id = e.Id, Kind = e.Kind!, Tool = tool,
                    Command = CheckLimits.Clip(e.Command, CheckLimits.MaxCommandChars),
                    Argv = e.Argv?.Take(64).ToList(),
                    Cwd = CheckLimits.Clip(e.Cwd, CheckLimits.MaxPathChars),
                    RepoRoot = CheckLimits.Clip(e.RepoRoot, CheckLimits.MaxPathChars),
                    ProcessId = e.ProcessId, SessionManagerId = e.SessionManagerId,
                    StartedAt = e.StartedAt, EndedAt = e.EndedAt, State = e.State!, ExitCode = e.ExitCode,
                    Counts = new CheckCounts(e.Errors, e.Warnings, e.Passed, e.Failed, e.Skipped),
                    Diagnostics = (e.Diagnostics ?? []).Where(d => d is { Message: not null, Severity: not null }).Take(CheckLimits.MaxDiagnostics).ToList(),
                    FailedTests = (e.FailedTests ?? []).Where(t => t is { Name: not null }).Take(CheckLimits.MaxFailedTests).ToList(),
                    Source = e.Source ?? CheckSources.Output,
                    Truncated = e.Truncated,
                    AdapterError = CheckLimits.Clip(e.AdapterError, CheckLimits.MaxMessageChars),
                    Stopped = e.Stopped,
                });
            }
            return runs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"checks: {path} could not be read: {ex.GetType().Name}");
            return [];
        }
    }

    /// <summary>Replaces the file with <paramref name="runs"/> (oldest first). False (logged) when it could not be written.</summary>
    public bool Save(IReadOnlyList<CheckRun> runs)
    {
        lock (_writeGate)
        {
            var entries = runs.Select(ToEntry).ToList();
            byte[] bytes;
            // Too big: drop the oldest until it fits. Never write a file the loader would refuse.
            while (true)
            {
                bytes = JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, entries), Json);
                if (bytes.Length <= MaxBytes || entries.Count == 0) break;
                entries.RemoveRange(0, Math.Max(1, entries.Count / 4));
            }

            var tmp = path + ".tmp";
            try
            {
                var dir = System.IO.Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);
                _space ??= new DiskSpaceGuard(path, DiskSpaceGuard.FloorFromEnvironment(), "check record writes");
                if (!_space.HasRoom(out var transition))
                {
                    if (transition is not null) ServerLog.Log($"checks: {transition}; the previous record is kept");
                    return false;
                }
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                SharedFile.Replace(tmp, path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"checks: {path} could not be written: {ex.GetType().Name}");
                try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
                return false;
            }
        }
    }

    private static Entry ToEntry(CheckRun r) => new(
        r.Id, r.Kind, r.Tool, r.Command, r.Argv?.ToList(), r.Cwd, r.RepoRoot, r.ProcessId, r.SessionManagerId,
        r.StartedAt, r.EndedAt, r.State, r.ExitCode, r.Counts.Errors, r.Counts.Warnings, r.Counts.Passed, r.Counts.Failed,
        r.Counts.Skipped, r.Diagnostics.Take(MaxPersistedDiagnostics).ToList(), r.FailedTests.Take(MaxPersistedFailedTests).ToList(),
        r.Source, r.Truncated || r.Diagnostics.Count > MaxPersistedDiagnostics || r.FailedTests.Count > MaxPersistedFailedTests,
        r.AdapterError, r.Stopped);
}
