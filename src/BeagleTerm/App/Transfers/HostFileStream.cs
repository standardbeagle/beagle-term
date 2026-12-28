using System.Text.RegularExpressions;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Transfers;

/// <summary>
/// Reads up to <paramref name="length"/> bytes of the one file being downloaded, from <paramref name="offset"/>; the whole
/// file in one read when the length is <see cref="HostFileSlice.WholeLength"/>.
/// </summary>
internal delegate Task<HostFileSlice> HostSliceReader(long offset, long length, CancellationToken ct);

/// <summary>
/// A file on a host, read front to back in slices. Holds one slice at a time whatever the file's length, asks for the next
/// one only when the last was taken (a slow receiver slows the reading, it never fills a queue), and never joins slices of
/// two different files: the first slice fixes the file and the length, and a later one that differs ends the download.
/// <para>
/// A file that only got longer (a live log) is not a different one: the download ends, complete, at the length the file had
/// when it started, and <see cref="AsOf"/> says so. "Only longer" is the same file by the host's own identity, never shorter
/// than any slice saw it, and never written to without getting longer. What no slice can show is a file rewritten in place and
/// already longer than before by the next look: that reads as growth. A host that names no identity gets no such allowance.
/// </para>
/// </summary>
internal sealed partial class HostFileStream
{
    /// <summary>What a busy host is given before the download gives up. Any slice that arrives starts it over.</summary>
    internal static readonly TimeSpan BusyPatience = TimeSpan.FromMinutes(2);

    private readonly HostSliceReader _read;
    private readonly int _sliceBytes;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;
    private readonly Source _source;
    private readonly long _end;
    /// <summary>Growth is another file too, at every slice and not only at the first of a resumed reader.</summary>
    private readonly bool _oneVersion;
    private byte[]? _next;
    private long _offset;

    /// <summary>What is known of the file, shared by every reader of one download.</summary>
    private sealed class Source(HostFileSlice first, DateTimeOffset started)
    {
        public readonly long Size = first.TotalSize;
        public readonly string? Identity = first.Identity;
        /// <summary>Of the first look: what a resumed download must find again.</summary>
        public readonly string? Version = first.Version;
        public readonly DateTimeOffset Started = started;
        /// <summary>The longest the file was seen, and its version then. Replaced under this object's lock.</summary>
        public volatile Look Last = new(first.TotalSize, first.Version);
        public volatile bool Grew;
    }

    private sealed record Look(long Length, string? Version);

    private HostFileStream(HostSliceReader read, int sliceBytes, Func<TimeSpan, CancellationToken, Task> pause, string mimeType,
        Source source, long offset, long end, bool oneVersion = false)
    {
        (_read, _sliceBytes, _pause, MimeType) = (read, sliceBytes, pause, mimeType);
        (_source, _offset, _end, _oneVersion) = (source, offset, end, oneVersion);
    }

    /// <summary>How long the file was at the start: what a whole download is, whatever the file does since.</summary>
    public long TotalSize => _source.Size;
    public string MimeType { get; }

    /// <summary>When the file was as long as what was downloaded, if it has grown since; null when it did not.</summary>
    public DateTimeOffset? AsOf => _source.Grew ? _source.Started : null;

    /// <summary>Whether a later read can be told to be of the same file: a released host does not say what it read.</summary>
    public bool CanResume => _source.Last.Version is not null;

    /// <summary>Reads the first slice, which says how long the file is.</summary>
    /// <exception cref="FileDownloadException">The host refused.</exception>
    public static async Task<HostFileStream> OpenAsync(HostSliceReader read, int sliceBytes, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? pause = null)
    {
        pause ??= Task.Delay;
        // Of the attempt that was answered: a busy host may have been asked for minutes.
        var started = DateTimeOffset.UtcNow;
        HostSliceReader timed = (offset, length, token) =>
        {
            started = DateTimeOffset.UtcNow;
            return read(offset, length, token);
        };
        var first = await ReadAsync(timed, 0, sliceBytes, pause, ct);
        // A released host reads slices but does not say which state of the file each came from, so a change half-way would go
        // unseen. Its file is taken in one read instead, which that host does up to its own limit and refuses above it.
        if (first is { Version: null, WholeFile: false } && first.Content!.LongLength < first.TotalSize)
            first = await ReadAsync(timed, 0, HostFileSlice.WholeLength, pause, ct);
        var stream = new HostFileStream(read, sliceBytes, pause, first.MimeType, new Source(first, started), 0, first.TotalSize);
        stream.Take(first, stream._source.Last);
        return stream;
    }

    /// <summary>
    /// Another reader of the same download, for the bytes from <paramref name="offset"/> up to <paramref name="end"/>. Its first
    /// slice is read here, so whether the file is still the one the download began with is known before anything is sent. Growth is
    /// refused here, unlike between slices: a file rewritten and longer looks the same, and hours may lie between the two looks.
    /// With <paramref name="oneVersion"/> it is refused between slices as well.
    /// </summary>
    /// <exception cref="FileDownloadException">The file changed, or the host refused.</exception>
    public async Task<HostFileStream> ResumeAsync(long offset, long end, CancellationToken ct, bool oneVersion = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(offset, end);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(end, TotalSize);
        if (!CanResume) throw FileDownloadException.Changed();
        var stream = new HostFileStream(_read, _sliceBytes, _pause, MimeType, _source, offset, end, oneVersion);
        await stream.FillAsync(ct, unchanged: true);
        return stream;
    }

    /// <summary>The next bytes, or null once all of them have been handed out.</summary>
    /// <exception cref="FileDownloadException">The file changed, or the host refused.</exception>
    public async Task<byte[]?> NextAsync(CancellationToken ct)
    {
        if (_next is null && _offset < _end) await FillAsync(ct);
        if (_next is not { Length: > 0 } slice) return null;
        _next = null;
        _offset += slice.Length;
        return slice;
    }

    private async Task FillAsync(CancellationToken ct, bool unchanged = false)
    {
        // Before the read: another reader may see the file longer while this one waits for its answer.
        var before = _source.Last;
        var slice = await ReadAsync(_read, _offset, Math.Min(_sliceBytes, _end - _offset), _pause, ct);
        if ((unchanged || _oneVersion) && (slice.Changed || slice.TotalSize != _source.Size || slice.Version != _source.Version)) throw FileDownloadException.Changed();
        Take(slice, before);
    }

    private void Take(HostFileSlice slice, Look before)
    {
        var bytes = slice.Content!.LongLength;
        var longer = slice.TotalSize > before.Length;
        // Not left to the version: where a file's making is not in it (a Linux host), a copy that kept the time looks the same.
        if (slice.Identity != _source.Identity) throw FileDownloadException.Changed();
        if (slice.TotalSize < before.Length || (!longer && slice.Version != before.Version) || (slice.Changed && !slice.Grew))
            throw FileDownloadException.Changed();
        if (longer || slice.Changed)
        {
            if (_source.Identity is null) throw FileDownloadException.Changed();
            _source.Grew = true;
        }
        lock (_source)
        {
            var last = _source.Last;
            // As long as another reader saw it, and not the same: written to without growing.
            if (slice.TotalSize == last.Length && slice.Version != last.Version) throw FileDownloadException.Changed();
            if (slice.TotalSize > last.Length) _source.Last = new Look(slice.TotalSize, slice.Version);
        }
        // Short is fine (the next read starts where it ended); nothing before the end, or past it, is another file.
        if ((bytes == 0 && _offset < _end) || _offset + bytes > _end) throw FileDownloadException.Changed();
        _next = slice.Content;
    }

    private static async Task<HostFileSlice> ReadAsync(HostSliceReader read, long offset, long length,
        Func<TimeSpan, CancellationToken, Task> pause, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        var wait = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            HostFileSlice slice;
            // Said here, or the saver would take it for a failure to write.
            try { slice = await read(offset, length, ct); }
            catch (Exception ex) when (ex is not (FileDownloadException or OutOfMemoryException)
                                       && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                throw FileDownloadException.ConnectionLost(ex);
            }
            if (slice.Error is null && slice.Content is not null) return slice;
            if (slice.ErrorCode == "busy")
            {
                if (waited >= BusyPatience) throw FileDownloadException.Busy();
                await pause(wait, ct);
                waited += wait;
                wait = wait * 2 < TimeSpan.FromSeconds(5) ? wait * 2 : TimeSpan.FromSeconds(5);
                continue;
            }
            if (slice.ErrorCode == HostFileSlice.NoAnswer) throw FileDownloadException.ConnectionLost(new IOException(slice.Error));
            // Shorter than where this download already is.
            if (offset > 0 && slice.ErrorCode == "range") throw FileDownloadException.Changed();
            var error = slice.Error ?? "The host sent no content";
            throw OldHostCap().IsMatch(error) ? FileDownloadException.HostTooOld() : FileDownloadException.Refused(error);
        }
    }

    /// <summary>
    /// How a host from before uncapped slices says no to a large file. Released daemons gave it no code, so these fixed words are
    /// all there is to tell it by; no current daemon answers a slice with them.
    /// </summary>
    [GeneratedRegex(@"^File exceeds the \d+ MB limit")]
    private static partial Regex OldHostCap();
}
