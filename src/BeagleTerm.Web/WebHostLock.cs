using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.Web;

/// <summary>
/// One web host per instance: an exclusive handle on the instance's <c>web.lock</c>
/// (<see cref="BeagleTermPaths.WebLockPathFor"/>), held for the life of the process. The OS drops it when the
/// process dies, however it dies, so a crash leaves nothing to clean up. Beside it the holder publishes
/// <c>web.json</c> (pid, port, url — never a secret) for <c>beaglectl web</c>, and removes it on dispose.
/// </summary>
internal sealed class WebHostLock : IDisposable
{
    private readonly FileStream _handle;
    private string? _infoPath;

    private WebHostLock(FileStream handle) => _handle = handle;

    public string LockPath => _handle.Name;

    /// <summary>The lock, or null when another process (or another holder in this one) has it.</summary>
    public static WebHostLock? TryAcquire(string lockPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(lockPath))!);
        try
        {
            // FileShare.None is a share-mode lock on Windows and an flock(LOCK_EX|LOCK_NB) on Unix: a second
            // open fails either way, in this process or another.
            var handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new WebHostLock(handle);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Publishes where this host listens, and the arguments it was started with (<c>args</c>) so the app's update
    /// path can start it again the same way. Written to a temp file and renamed, so a reader never sees half.
    /// </summary>
    public void PublishInfo(string infoPath, int port, IReadOnlyList<string>? args = null)
    {
        var info = new
        {
            pid = Environment.ProcessId,
            port,
            url = $"http://127.0.0.1:{port}/",
            startedAt = DateTimeOffset.UtcNow.ToString("o"),
            args = args ?? [],
        };
        var temp = infoPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(info));
        File.Move(temp, infoPath, overwrite: true);
        _infoPath = infoPath;
    }

    public void Dispose()
    {
        if (_infoPath is { } info)
        {
            try { File.Delete(info); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        _handle.Dispose();
    }
}
