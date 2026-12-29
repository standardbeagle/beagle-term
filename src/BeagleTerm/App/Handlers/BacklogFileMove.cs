using System.Text.Json;
using BeagleTerm.App.Transfers;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The files attached to an item, on their way to another host: read in slices on the one and uploaded to the other as if they were
/// attached there, so one slice is in memory at a time. It is done before the item is held back, for a move has a minute and a file can
/// take longer; what is attached to an item never changes. Disposed, what nobody took is given up.
/// </summary>
internal sealed class BacklogFileMove : IAsyncDisposable
{
    /// <summary>What such an upload is for; the daemon's <c>BacklogFiles.UploadKey</c>.</summary>
    internal const string UploadKey = "backlog:add";

    internal const string TooOld = "The other host's session server is too old to take the attached files";
    private const int MaxFiles = 32, MaxPathChars = 4096, MaxNameChars = 512, MaxTypeChars = 160;

    private readonly List<HostFileUpload> _uploads = [];
    private readonly List<string> _ids = [];

    /// <summary>What <c>backlog.add</c> takes as <c>files</c>.</summary>
    public IReadOnlyList<object> References => [.. _ids.Select(id => new { uploadId = id })];

    public int Count => _ids.Count;

    /// <param name="files">What <c>backlog.files</c> said.</param>
    /// <exception cref="FileUploadException">One did not get there.</exception>
    /// <exception cref="FileDownloadException">One could not be read.</exception>
    public async Task CopyAsync(ISessionBridge here, ISessionBridge there, JsonElement files, CancellationToken ct)
    {
        if (files.GetArrayLength() > MaxFiles) throw FileUploadException.Refused("It has too many files");
        foreach (var file in files.EnumerateArray())
        {
            if (BacklogHostMessageHandler.Str(file, "path", MaxPathChars) is not { } path || BacklogHostMessageHandler.Str(file, "name", MaxNameChars) is not { } name
                || !file.TryGetProperty("bytes", out var b) || !b.TryGetInt64(out var bytes) || bytes < 0)
                throw FileUploadException.Refused("Its host did not say what is attached to it");
            var upload = new HostFileUpload((method, args, token) => there.SendRequestAsync(method, args, token));
            _uploads.Add(upload);
            var source = new Reader(here, path, bytes);
            _ids.Add(await upload.AttachAsync(name, bytes, BacklogHostMessageHandler.Str(file, "type", MaxTypeChars), UploadKey, source.ReadAsync, ct).ConfigureAwait(false));
        }
    }

    public async ValueTask DisposeAsync()
    {
        // An upload the item took is not known there any more, and is not given up by this.
        foreach (var upload in _uploads) await upload.GiveUpAsync().ConfigureAwait(false);
    }

    /// <summary>One file of a host by offset. The reads follow each other but for a resumed upload, which goes back.</summary>
    private sealed class Reader(ISessionBridge host, string path, long length)
    {
        private HostFileStream? _file, _at;
        private ReadOnlyMemory<byte> _slice;
        private long _from;

        public async Task ReadAsync(long offset, Memory<byte> into, CancellationToken ct)
        {
            while (into.Length > 0)
            {
                if (_at is null || offset < _from || offset > _from + _slice.Length)
                {
                    _file ??= await HostFileStream.OpenAsync(SliceAsync, HostFileSource.SliceBytes, ct).ConfigureAwait(false);
                    if (_file.TotalSize != length) throw FileUploadException.Changed();
                    _at = offset == 0 && _at is null ? _file : await _file.ResumeAsync(offset, length, ct).ConfigureAwait(false);
                    (_slice, _from) = (default, offset);
                }
                var have = _slice[(int)(offset - _from)..];
                if (have.Length == 0)
                {
                    _from += _slice.Length;
                    _slice = await _at.NextAsync(ct).ConfigureAwait(false) ?? throw FileUploadException.Changed();
                    continue;
                }
                var count = Math.Min(have.Length, into.Length);
                have[..count].CopyTo(into);
                (into, offset) = (into[count..], offset + count);
            }
        }

        private async Task<HostFileSlice> SliceAsync(long offset, long count, CancellationToken ct) =>
            HostFileSlice.From(await host.SendRequestAsync("file.serve", HostFileSlice.RequestThrough(path, null, offset, count), ct).ConfigureAwait(false), offset);
    }
}
