using System.Text.Json;
using BeagleTerm.Formatting;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whose dates and clock this host writes in: the one rule for text made here (bctl, a terminal program, a push).
///
/// <list type="number">
/// <item>Of the connected windows that reported, the one the user used last. A report says how long ago that was, so a window
/// that comes back after a dropped connection or a restart of this host keeps its place, whatever the order they return in.</item>
/// <item>None connected: the last one that counted when a report came, marked stale. Kept on disk, so a restart does not
/// forget the user. A window that leaves does not hand this to one used before it, whichever is cleaned up first.</item>
/// <item>None ever: this host's own.</item>
/// </list>
///
/// A report belongs to its connection. One that arrives after its connection was cleaned up is refused under the same lock
/// that forgets it, so a window that left can never speak over the one in use (statewalk model viewer-formats).
/// A locale and a zone say where someone is: never logged here, never in telemetry.
/// </summary>
internal sealed class ViewerFormatsBook
{
    internal const string Window = "window", Stale = "stale", HostOwn = "host";
    private const long MaxBytes = 4096;

    internal sealed record Current(ViewerFormats Formats, string Source, DateTimeOffset? At);
    private sealed record Report(ViewerFormats Formats, DateTimeOffset Used, long Seq, DateTimeOffset At);
    private sealed record Doc(string? Locale, string? TimeZone, string? HourCycle, int? FirstDay, DateTimeOffset At);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Report> _windows = new(StringComparer.Ordinal);
    private (ViewerFormats Formats, DateTimeOffset At)? _last;
    private DateTimeOffset _savedAt;

    public ViewerFormatsBook(string? path, TimeProvider? time = null)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _last = Load();
        _savedAt = _last?.At ?? DateTimeOffset.MinValue;
    }

    /// <summary>What this daemon writes in now, for a text made far from the handler that keeps the book.</summary>
    public static ViewerFormats Here => PtyEnvironment.ViewerFormats?.Now.Formats ?? ViewerFormats.Host();

    public Current Now { get { lock (_lock) return NowLocked(); } }

    private Current NowLocked()
    {
        Report? best = null;
        foreach (var r in _windows.Values)
            // None used yet: the last to report, which no order of a dictionary decides.
            if (best is null || r.Used > best.Used || r.Used == best.Used && r.At > best.At) best = r;
        if (best is not null) return new(best.Formats, Window, best.At);
        return _last is { } l ? new(l.Formats, Stale, l.At) : new(ViewerFormats.Host(), HostOwn, null);
    }

    /// <summary>
    /// A window's report. <paramref name="usedAgo"/>: how long ago the user last used it, null for never.
    /// <paramref name="seq"/>: the window's own count, so an older report handled later changes nothing. False when it was
    /// not kept: that, or the connection has gone. <paramref name="changed"/>: what this host writes in is now different.
    /// </summary>
    public bool Put(string clientId, ViewerFormats formats, TimeSpan? usedAgo, long seq, Func<bool> gone, out bool changed)
    {
        lock (_lock)
        {
            changed = false;
            if (gone() || _windows.TryGetValue(clientId, out var own) && own.Seq > seq) return false;
            var before = NowLocked();
            var at = _time.GetUtcNow();
            _windows[clientId] = new(formats, usedAgo is { } ago ? at - ago : DateTimeOffset.MinValue, seq, at);
            var after = NowLocked();
            changed = before.Formats != after.Formats || before.Source != after.Source;
            var kept = _last?.Formats == after.Formats;
            _last = (after.Formats, at);
            // Its age is what a stale answer says, and a host that is killed says nothing more: at most an hour behind.
            if (!kept || at - _savedAt >= TimeSpan.FromHours(1)) Save();
            return true;
        }
    }

    public bool Forget(string clientId)
    {
        lock (_lock)
        {
            var before = NowLocked();
            if (!_windows.Remove(clientId, out var left)) return false;
            var after = NowLocked();
            if (_last?.Formats == left.Formats)
            {
                _last = (left.Formats, _time.GetUtcNow());
                Save();
            }
            return before.Formats != after.Formats || before.Source != after.Source;
        }
    }

    private (ViewerFormats, DateTimeOffset)? Load()
    {
        if (_path is null) return null;
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length > MaxBytes) return null;
            var d = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(_path), Json);
            return d is not null && ViewerFormats.From(d.Locale, d.TimeZone, d.HourCycle, d.FirstDay).Formats is { } f ? (f, d.At) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"viewer formats could not be read: {ex.GetType().Name}; this host's own are used until a window reports");
            return null;
        }
    }

    private void Save()
    {
        if (_path is null || _last is not { } last) return;
        _savedAt = last.At;
        var tmp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var f = last.Formats;
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new Doc(f.Locale, f.TimeZone, f.HourCycle, f.FirstDay, last.At), Json));
            SharedFile.Replace(tmp, _path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"viewer formats could not be kept: {ex.GetType().Name}; a restart will not remember them");
            try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
        }
    }
}
