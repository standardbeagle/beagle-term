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
    private byte[]? _next;
    private readonly string? _identity;
    private readonly DateTimeOffset _started;
    // The file as the last slice saw it.
    private long _length;
    private string? _version;
    private bool _grew;
    private long _offset;

    private HostFileStream(HostSliceReader read, int sliceBytes, Func<TimeSpan, CancellationToken, Task> pause, HostFileSlice first,
        DateTimeOffset started)
    {
        (_read, _sliceBytes, _pause) = (read, sliceBytes, pause);
        (_next, TotalSize, MimeType, _started) = (first.Content, first.TotalSize, first.MimeType, started);
        (_length, _version, _identity) = (first.TotalSize, first.Version, first.Identity);
        Check(first);
    }

    public long TotalSize { get; }
    public string MimeType { get; }

    /// <summary>When the file was as long as what was downloaded, if it has grown since; null when it did not.</summary>
    public DateTimeOffset? AsOf => _grew ? _started : null;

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
        return new HostFileStream(read, sliceBytes, pause, first, started);
    }

    /// <summary>The next bytes, or null once the whole file has been handed out.</summary>
    /// <exception cref="FileDownloadException">The file changed, or the host refused.</exception>
    public async Task<byte[]?> NextAsync(CancellationToken ct)
    {
        if (_next is { } first)
        {
            _next = null;
            _offset = first.Length;
            return first.Length == 0 ? null : first;
        }
        if (_offset >= TotalSize) return null;

        var slice = await ReadAsync(_read, _offset, Math.Min(_sliceBytes, TotalSize - _offset), _pause, ct);
        Check(slice);
        _offset += slice.Content!.Length;
        return slice.Content;
    }

    private void Check(HostFileSlice slice)
    {
        var (bytes, offset, total) = (slice.Content!.LongLength, _offset, TotalSize);
        var longer = slice.TotalSize > _length;
        if (slice.TotalSize < _length || (!longer && slice.Version != _version) || (slice.Changed && !slice.Grew))
            throw FileDownloadException.Changed();
        if (longer || slice.Changed)
        {
            if (_identity is null || slice.Identity != _identity) throw FileDownloadException.Changed();
            _grew = true;
        }
        (_length, _version) = (slice.TotalSize, slice.Version);
        // Short is fine (the next read starts where it ended); nothing before the end, or past it, is another file.
        if ((bytes == 0 && offset < total) || offset + bytes > total) throw FileDownloadException.Changed();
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
