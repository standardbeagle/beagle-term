using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Module packages on their way in, one slice per request, so a package of any size crosses the bridge in small frames and is
/// never held in memory. Each is a file in the folder it will be installed into (the disk that must have the room), deleted when
/// its handle closes: after the install, when the sender drops it, or when the sender's connection ends.
/// </summary>
internal sealed class ModulePackageUploads(Func<string> folder, Func<string, DiskRoom>? room = null)
{
    /// <summary>The most one slice carries, so a frame stays far below the frame limit.</summary>
    internal const int MaxSliceBytes = 1024 * 1024;

    /// <summary>Packages one client may have on the way at a time.</summary>
    internal const int MaxPerClient = 8;

    private const string Prefix = ".beagleterm-package-";
    private static readonly TimeSpan LeftBehindAfter = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<(string Client, string Id), Upload> _uploads = new();

    internal int Count => _uploads.Count;

    private sealed class Upload(FileStream file, DiskRoom room, long length)
    {
        public FileStream File => file;
        public DiskRoom Room => room;
        public long Length => length;
        /// <summary>A slice is being written, or the package was handed out: whoever holds this owns the file.</summary>
        public SemaphoreSlim Turn { get; } = new(1, 1);
    }

    /// <summary>Adds a slice; the first (offset 0) opens the package. Answers why it was refused, or null.</summary>
    /// <param name="length">How long the whole package is.</param>
    public async Task<string?> AddAsync(string client, string id, long offset, long length, byte[] slice, CancellationToken ct)
    {
        if (!Guid.TryParseExact(id, "N", out var parsed)) return "Invalid 'uploadId' parameter";
        if (slice.Length is 0 or > MaxSliceBytes || length <= 0 || offset < 0 || offset > length - slice.Length)
            return "Invalid module package slice";

        var key = (client, parsed.ToString("N"));
        if (offset == 0)
        {
            if (_uploads.Keys.Count(k => k.Client == client) >= MaxPerClient) return "Too many modules are being installed at once; try again";
            var dir = folder();
            Directory.CreateDirectory(dir);
            RemoveLeftBehind(dir);
            var disk = room?.Invoke(dir) ?? new DiskRoom(dir);
            if (!disk.HasRoomFor(length, out var free)) return NoSpace(length, free);
            var created = new Upload(Open(Path.Combine(dir, Prefix + key.Item2)), disk, length);
            if (!_uploads.TryAdd(key, created))
            {
                await created.File.DisposeAsync();
                return "Invalid module package slice";
            }
        }

        if (!_uploads.TryGetValue(key, out var upload)) return "The module package is no longer being received; install it again";
        try
        {
            await upload.Turn.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Drop(client, id); // The connection ended, maybe between its clean-up and this upload being listed.
            throw;
        }
        try
        {
            if (!_uploads.ContainsKey(key)) return "The module package is no longer being received; install it again";
            if (upload.Length != length || upload.File.Length != offset) return "Invalid module package slice";
            if (!upload.Room.HasRoomFor(length - offset, out var free))
            {
                Remove(key, upload);
                return NoSpace(length - offset, free);
            }
            upload.File.Position = offset;
            await upload.File.WriteAsync(slice, ct);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Remove(key, upload);
            if (DiskRoom.IsDiskFull(ex)) return NoSpace(length - offset, upload.Room.Free);
            throw;
        }
        finally
        {
            upload.Turn.Release();
            if (ct.IsCancellationRequested) Drop(client, id);
        }
    }

    /// <summary>
    /// Hands out a package that has fully arrived; the caller owns it now, and disposing it deletes the file. Null when it is
    /// unknown or incomplete.
    /// </summary>
    public Stream? Take(string client, string id)
    {
        if (!_uploads.TryGetValue((client, id), out var upload) || !upload.Turn.Wait(0)) return null;
        try
        {
            if (upload.File.Length != upload.Length || !_uploads.TryRemove((client, id), out _)) return null;
            upload.File.Position = 0;
            return upload.File;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            upload.Turn.Release();
        }
    }

    /// <summary>The sender gave up on this package.</summary>
    public void Drop(string client, string id)
    {
        if (_uploads.TryRemove((client, id), out var upload)) Close(upload);
    }

    /// <summary>The sender's connection ended: what it had not finished sending goes.</summary>
    public void DropAll(string client)
    {
        foreach (var key in _uploads.Keys.Where(k => k.Client == client).ToList()) Drop(key.Client, key.Id);
    }

    /// <summary>Called with the turn held.</summary>
    private void Remove((string, string) key, Upload upload)
    {
        if (_uploads.TryRemove(key, out _)) upload.File.Dispose();
    }

    /// <summary>Closes the file once a slice still being written is done, without holding up the caller for it.</summary>
    private static void Close(Upload upload)
        => _ = upload.Turn.WaitAsync().ContinueWith(_ =>
        {
            upload.File.Dispose();
            upload.Turn.Release();
        }, TaskScheduler.Default);

    private static FileStream Open(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous, BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    /// <summary>On Unix a server that was killed leaves its files behind; nothing sends one package for a day.</summary>
    private static void RemoveLeftBehind(string dir)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(dir, Prefix + "*"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > LeftBehindAfter)
                    File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only housekeeping; the upload itself says if the folder cannot be written.
        }
    }

    internal static string NoSpace(long needed, long free)
        => $"Not enough disk space on this host: the module package needs {DiskRoom.Describe(needed, free)}";
}
