using System.Globalization;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Cleanup;

internal enum OwnerState { Unknown, Runs, Ended }

/// <summary>
/// Reads the file with which a temporary folder says whose it is: JSON with <c>pid</c>, <c>startTicks</c> (when that process began, in
/// .NET's UTC ticks) and <c>machine</c>, or lines <c>pid=</c> and <c>start=</c> (in the kernel's clock ticks). A process number alone
/// proves only that its owner has ended: another process may have it now. A time of day proves less: when the clock was set since, the
/// same process began at another one.
/// </summary>
internal static class FolderOwner
{
    private const int MaxBytes = 64 * 1024;

    public static OwnerState Of(string folder, IReadOnlyList<string> files, Func<int, ProcessBirth?> process)
    {
        foreach (var path in files.Select(f => Path.Combine(folder, f)))
            try
            {
                if (FileFacts.Of(path) is not { IsFile: true, Size: <= MaxBytes }) continue;
                var text = File.ReadAllText(path);
                var state = text.TrimStart().StartsWith('{') ? OfJson(text, process) : OfLines(text, process);
                if (state != OwnerState.Unknown) return state;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return OwnerState.Unknown;
    }

    private static OwnerState OfJson(string text, Func<int, ProcessBirth?> process)
    {
        using var doc = JsonDocument.Parse(text);
        var o = doc.RootElement;
        if (!o.TryGetProperty("pid", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var pid)
            || !o.TryGetProperty("machine", out var m) || m.ValueKind != JsonValueKind.String || m.GetString() != Environment.MachineName) return OwnerState.Unknown;
        if (process(pid) is not { } birth) return OwnerState.Ended;
        if (!o.TryGetProperty("startTicks", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out var start) || birth.UtcTicks is not { } now) return OwnerState.Runs;
        // Some systems report the start rounded to the second.
        return Math.Abs(now - start) <= 2 * TimeSpan.TicksPerSecond ? OwnerState.Runs : OwnerState.Unknown;
    }

    private static OwnerState OfLines(string text, Func<int, ProcessBirth?> process)
    {
        var said = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
            if (line.Trim().Split('=', 2) is [var key, var value]) said[key] = value;
        if (!said.TryGetValue("pid", out var p) || !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return OwnerState.Unknown;
        if (process(pid) is not { } birth) return OwnerState.Ended;
        return said.TryGetValue("start", out var s) && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var start) && start != birth.Ticks
            ? OwnerState.Ended : OwnerState.Runs;
    }
}
