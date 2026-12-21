namespace BeagleTerm.Tests;

/// <summary>
/// A test's own directory for cases that bind Unix sockets, or compare natural socket names, under it:
/// a random 0700 directory removed on <see cref="Dispose"/>, like <see cref="TestTempDir"/>, but placed
/// where a socket path stays short. A socket path is bounded (sun_path, 108 bytes; the product's budget
/// is 100), and the run's temp root can eat most of that by itself: under fleet-run it is
/// <c>/tmp/fr.XXXXXX/t/tman-XXXXXX/t/beagle-run-testhost-&lt;pid&gt;/</c>, about 60 bytes, and the
/// socket-bearing tests failed there on nothing but the machine's temp path.
///
/// <para>So it goes in the user's runtime directory (<c>$XDG_RUNTIME_DIR</c>, e.g. <c>/run/user/1000</c>)
/// when there is one: private to the user, short, and the place sockets belong. That is not the shared
/// temp directory R9 keeps tests out of. Without one (Windows, macOS, a container) it is a
/// <see cref="TestTempDir"/>, exactly as before.</para>
/// </summary>
public sealed class ShortSocketDir : IDisposable
{
    private readonly TestTempDir? _fallback;
    private int _disposed;

    private ShortSocketDir(string path, TestTempDir? fallback)
    {
        Path = path;
        _fallback = fallback;
    }

    /// <summary>The directory's full path.</summary>
    public string Path { get; }

    /// <summary>A new, empty private directory with a short path when the host has a runtime directory.</summary>
    public static ShortSocketDir Create(string prefix = "s")
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!OperatingSystem.IsWindows() && !string.IsNullOrEmpty(runtime) && System.IO.Path.IsPathRooted(runtime)
            && Directory.Exists(runtime))
        {
            var safe = new string(prefix.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(8).ToArray());
            try
            {
                string path;
                do path = System.IO.Path.Combine(runtime, $"btt-{safe}-{Guid.NewGuid().ToString("N")[..8]}");
                while (Directory.Exists(path));
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return new ShortSocketDir(path, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A runtime directory this process cannot write: the run's temp root, as before.
            }
        }
        var dir = TestTempDir.Create(prefix);
        return new ShortSocketDir(dir.Path, dir);
    }

    /// <summary>A path inside the directory (not created).</summary>
    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public static implicit operator string(ShortSocketDir dir) => dir.Path;

    public override string ToString() => Path;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        if (_fallback is not null)
        {
            _fallback.Dispose();
            return;
        }
        try
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // still held (a socket a killed child bound): the runtime directory is emptied at logout
        }
    }
}
