using System.Text;
using System.Text.Json;

namespace BeagleTerm.Services.Diagnostics;

/// <summary>
/// Structured diagnostic trace — opt-in via BEAGLE_TRACE env var.
/// Emits JSONL to trace/beagle-trace-{pid}-{yyyyMMdd}.jsonl in this instance's log directory.
///
/// Zero cost when disabled: every instrumentation site begins with
/// <c>if (!BeagleTrace.IsEnabled(Category.X)) return;</c> — a single bitmask test
/// and branch with no allocations.
///
/// Env var syntax:
///   BEAGLE_TRACE=routing           — only routing
///   BEAGLE_TRACE=routing,bridge    — comma-separated
///   BEAGLE_TRACE=all               — everything
///   BEAGLE_TRACE=   (unset/empty)  — fully disabled
///
/// Unknown tokens are ignored silently (forward-compat for new categories).
/// Env var is parsed once on first access; subsequent calls hit the cached mask.
/// </summary>
public static class BeagleTrace
{
    [Flags]
    public enum Category
    {
        None      = 0,
        Routing   = 1 << 0,
        Pty       = 1 << 1,
        Bridge    = 1 << 2,
        Auth      = 1 << 3,
        Transport = 1 << 4,
        // Gates PerfTrace, which records latency spans to an in-memory ring rather than
        // this class's JSONL file — see PerfTrace for why the file path is unusable there.
        Perf      = 1 << 5,
        All       = Routing | Pty | Bridge | Auth | Transport | Perf,
    }

    private const string EnvVar = "BEAGLE_TRACE";

    // Cached parsed mask — populated on first IsEnabled() call.
    // Volatile read is sufficient: writers always produce a consistent value,
    // and worst case a racing thread re-parses (idempotent).
    private static volatile int s_maskPlusOne; // 0 = uninitialized; real value stored as mask+1

    // Lazily initialized when the first event is actually emitted.
    // Static field so a single writer is shared process-wide.
    private static readonly Lock s_writeLock = new();
    private static string? s_filePath;
    private static bool s_fileInitFailed;

    // Hook for tests: override the file path resolver. Process-wide; tests must reset.
    internal static Func<int, DateTime, string>? FilePathFactoryForTests;

    // Hook for tests: override env var reader. Process-wide; tests must reset.
    internal static Func<string?>? EnvReaderForTests;

    /// <summary>
    /// Hot-path gate. Returns true iff the cached mask includes <paramref name="category"/>.
    /// First call parses <c>BEAGLE_TRACE</c>; subsequent calls are a volatile read + mask test.
    /// </summary>
    public static bool IsEnabled(Category category)
    {
        var stored = s_maskPlusOne;
        if (stored == 0)
        {
            stored = ParseEnvMask() + 1;
            s_maskPlusOne = stored;
        }
        var mask = (Category)(stored - 1);
        return (mask & category) != 0;
    }

    /// <summary>
    /// Snapshot of currently enabled categories as lowercase names.
    /// Empty when tracing is disabled. Callers may serialize this directly to the
    /// <c>config:trace</c> message payload so the frontend console shim can mirror gating.
    /// </summary>
    public static IReadOnlyList<string> EnabledCategoryNames()
    {
        var stored = s_maskPlusOne;
        if (stored == 0)
        {
            stored = ParseEnvMask() + 1;
            s_maskPlusOne = stored;
        }
        var mask = (Category)(stored - 1);
        if (mask == Category.None) return Array.Empty<string>();

        // Build once; list is tiny (<=5). Do NOT include Category.All or Category.None —
        // the wire format is the set of atomic categories that are on.
        var list = new List<string>(6);
        if ((mask & Category.Routing)   != 0) list.Add("routing");
        if ((mask & Category.Pty)       != 0) list.Add("pty");
        if ((mask & Category.Bridge)    != 0) list.Add("bridge");
        if ((mask & Category.Auth)      != 0) list.Add("auth");
        if ((mask & Category.Transport) != 0) list.Add("transport");
        if ((mask & Category.Perf)      != 0) list.Add("perf");
        return list;
    }

    /// <summary>
    /// Force a re-read of the env var. Tests only. Also resets the JSONL writer so a fresh
    /// file path is resolved on the next emit.
    /// </summary>
    internal static void ResetForTests()
    {
        lock (s_writeLock)
        {
            s_maskPlusOne = 0;
            s_filePath = null;
            s_fileInitFailed = false;
        }
    }

    private static int ParseEnvMask()
    {
        var raw = EnvReaderForTests?.Invoke() ?? Environment.GetEnvironmentVariable(EnvVar);
        if (string.IsNullOrWhiteSpace(raw)) return 0;

        var mask = Category.None;
        foreach (var tokenSpan in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Match case-insensitively against enum names. Unknown tokens silently ignored.
            if (Enum.TryParse<Category>(tokenSpan, ignoreCase: true, out var cat))
            {
                mask |= cat;
            }
        }
        return (int)mask;
    }

    /// <summary>
    /// Emit a single JSONL record. No-op when category is not enabled.
    /// Caller-supplied <paramref name="detail"/> is flattened into the top-level object
    /// (properties merged with ts/pid/category/op). Pass a small anonymous type to avoid
    /// allocations in steady state — but this method runs only when enabled, so alloc is OK.
    /// </summary>
    public static void Emit(Category category, string op, object? detail = null)
    {
        if (!IsEnabled(category)) return;
        EmitCore(category, op, detail);
    }

    private static void EmitCore(Category category, string op, object? detail)
    {
        string line;
        try
        {
            line = BuildLine(category, op, detail);
        }
        catch
        {
            // Serialization failure — never let tracing crash the caller.
            return;
        }

        lock (s_writeLock)
        {
            if (s_fileInitFailed) return;
            if (s_filePath == null)
            {
                try
                {
                    var factory = FilePathFactoryForTests ?? DefaultFilePath;
                    s_filePath = factory(Environment.ProcessId, DateTime.UtcNow);
                    var dir = Path.GetDirectoryName(s_filePath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        BeagleTerm.Utilities.PrivateDirectory.Ensure(dir); // it can name hosts, commands and paths
                        BeagleTerm.App.DiagnosticLog.PruneOldLogs(dir, s_filePath, DateTime.UtcNow, "beagle-trace-*.jsonl");
                    }
                }
                catch
                {
                    s_fileInitFailed = true;
                    return;
                }
            }

            try
            {
                File.AppendAllText(s_filePath, line + "\n", Encoding.UTF8);
            }
            catch
            {
                // Disk full / permission loss — disable further writes in this process.
                s_fileInitFailed = true;
            }
        }
    }

    private static string BuildLine(Category category, string op, object? detail)
    {
        using var buffer = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", DateTime.UtcNow.ToString("O"));
            writer.WriteNumber("pid", Environment.ProcessId);
            writer.WriteString("category", category.ToString().ToLowerInvariant());
            writer.WriteString("op", op);

            if (detail != null)
            {
                // Serialize detail to an intermediate element so we can flatten its properties.
                // Avoids nesting ("detail": {...}) — matches the spec schema {ts, pid, category, op, ...detail}.
                var json = JsonSerializer.SerializeToElement(detail);
                if (json.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in json.EnumerateObject())
                    {
                        // Do not let detail overwrite reserved keys.
                        var name = prop.Name;
                        if (name is "ts" or "pid" or "category" or "op") continue;
                        prop.WriteTo(writer);
                    }
                }
            }

            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static string DefaultFilePath(int pid, DateTime utcNow)
    {
        var date = utcNow.ToString("yyyyMMdd");
        var logs = BeagleTerm.App.DiagnosticLog.DirectoryFor(BeagleTerm.Utilities.BeagleTermPaths.InstanceName,
            Environment.GetEnvironmentVariable(BeagleTerm.App.DiagnosticLog.DirectoryOverrideEnvVar));
        return Path.Combine(logs, "trace", $"beagle-trace-{pid}-{date}.jsonl");
    }

    /// <summary>Tests only: expose current resolved file path (may be null if nothing emitted yet).</summary>
    internal static string? CurrentFilePathForTests => s_filePath;
}
