using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The run history on disk (<c>FleetAllocations.DefaultRunHistoryPath</c>, in the data directory): every <see cref="FleetRunHour"/> the
/// aggregating daemon keeps, so a restart loses neither the history nor which runs it has counted.
/// <para>
/// Bounded (<see cref="MaxBytes"/>, on top of the history's own age and row bounds): a history that would not fit
/// is written without its oldest hours rather than not at all. Staged to a temp file, flushed to disk, read back
/// and parsed (a write that would not load again is never swapped in), then renamed over the old file — a
/// crash leaves the old history or the new one. A write is skipped while the disk is below the daemon's free
/// space floor (<see cref="DiskSpaceGuard"/>). Every failure is logged and leaves the old file and no temp file.
/// A file that cannot be read is moved aside once (<c>.unreadable</c>, replacing an earlier one) and logged, so
/// the next write does not destroy what a person may want to look at.
/// </para>
/// </summary>
internal sealed class FleetRunHistoryFile(string path, Func<string, long?>? freeBytes = null)
{
    internal const long MaxBytes = 32L * 1024 * 1024;
    private const int Version = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Doc(int Version, List<FleetRunHour>? Hours);

    private readonly Lock _writeGate = new();
    private DiskSpaceGuard? _space;

    public string Path => path;
    // This process's own stage: during a live upgrade the outgoing and the incoming daemon both write this file, and a
    // shared name let one rename the other's half-written stage over it (FleetFiles.StagePath).
    private string TempPath => FleetFiles.StagePath(path);

    /// <summary>The saved hours, oldest first; empty (logged) when there are none or they cannot be read.</summary>
    public IReadOnlyList<FleetRunHour> Load()
    {
        try
        {
            // A temp file left by a crash mid-write is never the record: the rename is what makes it one.
            if (File.Exists(TempPath)) File.Delete(TempPath);
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { SetAside($"is over {MaxBytes} bytes"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is null || doc.Version != Version) { SetAside($"is version {doc?.Version}, not {Version}"); return []; }
            return (doc.Hours ?? []).Where(h => h is not null).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"fleet: run history {path} could not be read: {ex.GetType().Name}");
            SetAside("could not be read");
            return [];
        }
    }

    private void SetAside(string why)
    {
        var aside = path + ".unreadable";
        try
        {
            File.Move(path, aside, overwrite: true);
            ServerLog.Log($"fleet: run history {path} {why}; moved to {aside} and starting a new one");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"fleet: run history {path} {why}, and could not be moved aside ({ex.GetType().Name})");
        }
    }

    /// <summary>Replaces the file with <paramref name="hours"/> (oldest first). False (logged) when it was not written.</summary>
    public bool Save(IReadOnlyList<FleetRunHour> hours)
    {
        lock (_writeGate)
        {
            var list = hours.ToList();
            byte[] bytes;
            while (true)
            {
                bytes = JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, list), Json);
                if (bytes.Length <= MaxBytes || list.Count == 0) break;
                var drop = Math.Max(1, list.Count / 8);
                ServerLog.Log($"fleet: run history over {MaxBytes} bytes; dropping its {drop} oldest hours");
                list.RemoveRange(0, drop);
            }
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
                _space ??= new DiskSpaceGuard(path, DiskSpaceGuard.HostFloor, "fleet run history writes", freeBytes);
                if (!_space.HasRoom(out var transition))
                {
                    if (transition is not null) ServerLog.Log($"fleet: {transition}; the previous run history is kept");
                    return false;
                }
                using (var fs = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
#if STATEWALK_SEAMS
                    StatewalkSeams.At("fleet.file.stage-open");
#endif
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                // Verify before the swap: what was staged must read back as the same history.
                var staged = JsonSerializer.Deserialize<Doc>(File.ReadAllText(TempPath), Json);
                if (staged?.Hours?.Count != list.Count) throw new IOException("the staged run history did not read back");
#if STATEWALK_SEAMS
                StatewalkSeams.At("fleet.file.staged");
#endif
                SharedFile.Replace(TempPath, path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                ServerLog.Log($"fleet: run history {path} could not be written: {ex.GetType().Name}; the previous one is kept");
                try { if (File.Exists(TempPath)) File.Delete(TempPath); } catch (Exception) { /* nothing more to do */ }
                return false;
            }
        }
    }
}
