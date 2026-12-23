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
/// two different files: the first slice fixes the length and version, and a later one that differs ends the download.
/// </summary>
internal sealed partial class HostFileStream
{
    /// <summary>What a busy host is given before the download gives up. Any slice that arrives starts it over.</summary>
    internal static readonly TimeSpan BusyPatience = TimeSpan.FromMinutes(2);

    private readonly HostSliceReader _read;
    private readonly int _sliceBytes;
    private readonly Func<TimeSpan, CancellationToken, Task> _pause;
    private byte[]? _next;
    private readonly string? _version;
    private long _offset;

    private HostFileStream(HostSliceReader read, int sliceBytes, Func<TimeSpan, CancellationToken, Task> pause, HostFileSlice first)
    {
        (_read, _sliceBytes, _pause) = (read, sliceBytes, pause);
        (_next, TotalSize, _version, MimeType) = (first.Content, first.TotalSize, first.Version, first.MimeType);
    }

    public long TotalSize { get; }
    public string MimeType { get; }

    /// <summary>Reads the first slice, which says how long the file is.</summary>
    /// <exception cref="FileDownloadException">The host refused.</exception>
    public static async Task<HostFileStream> OpenAsync(HostSliceReader read, int sliceBytes, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? pause = null)
    {
        pause ??= Task.Delay;
        var first = await ReadAsync(read, 0, sliceBytes, pause, ct);
        // A released host reads slices but does not say which state of the file each came from, so a change half-way would go
        // unseen. Its file is taken in one read instead, which that host does up to its own limit and refuses above it.
        if (first is { Version: null, WholeFile: false } && first.Content!.LongLength < first.TotalSize)
            first = await ReadAsync(read, 0, HostFileSlice.WholeLength, pause, ct);
        Check(first, 0, first.TotalSize, first.Version);
        return new HostFileStream(read, sliceBytes, pause, first);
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
        Check(slice, _offset, TotalSize, _version);
        _offset += slice.Content!.Length;
        return slice.Content;
    }

    private static void Check(HostFileSlice slice, long offset, long total, string? version)
    {
        var bytes = slice.Content!.LongLength;
        if (slice.Changed || slice.TotalSize != total || slice.Version != version) throw FileDownloadException.Changed();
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
