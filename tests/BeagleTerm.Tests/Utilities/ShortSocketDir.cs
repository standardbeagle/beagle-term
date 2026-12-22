namespace BeagleTerm.Tests;

/// <summary>
/// A test's own directory for cases that bind Unix sockets, or compare natural socket names, under it:
/// a random 0700 directory removed on <see cref="Dispose"/>, like <see cref="TestTempDir"/>, but placed
/// where a socket path stays short. A socket path is bounded (sun_path, 108 bytes; the product's budget
/// is 100), and the run's temp root can eat most of that by itself: under fleet-run it is
/// <c>/tmp/fr.XXXXXX/t/tman-XXXXXX/t/beagle-run-testhost-&lt;pid&gt;-&lt;random&gt;/</c>, about 70 bytes, and
/// the socket-bearing tests failed there on nothing but the machine's temp path.
///
/// <para>So on Unix it goes in the user's runtime directory (<c>$XDG_RUNTIME_DIR</c>, e.g. <c>/run/user/1000</c>)
/// when there is one: private to the user, short, and the place sockets belong. Without one (macOS, a container)
/// it goes directly in the temp directory, never under the deep run root: created exclusively (mkdtemp), mode
/// 0700, so the shared directory holds only a private, randomly named directory of this process's. On Windows it
/// is a <see cref="TestTempDir"/>.</para>
///
/// <para>Either way it is a <c>btt-*</c> directory carrying an <c>owner.json</c> (pid, start time, machine), and
/// <see cref="Path"/> is the empty <c>s</c> inside it, so a test that lists its directory sees only what it made.
/// A test host the runner kills never runs <see cref="Dispose"/>, so the first <see cref="Create"/> in
/// each host sweeps the <c>btt-*</c> directories whose owner is provably gone — the rule of the run root
/// (<see cref="TestTemp.SweepDeadOwnedDirectories"/>). Nothing else empties a runtime directory before logout.</para>
/// </summary>
public sealed class ShortSocketDir : IDisposable
{
    internal const string Prefix = "btt-";

    private static readonly object SweepLock = new();
    private static readonly HashSet<string> Swept = new(StringComparer.Ordinal);

    private readonly TestTempDir? _fallback;
    private readonly string _owned;
    private int _disposed;

    private ShortSocketDir(string path, TestTempDir? fallback)
    {
        Path = path;
        _owned = path;
        _fallback = fallback;
    }

    /// <summary>The empty, private <c>s</c> inside an owned <c>btt-*</c> directory.</summary>
    private ShortSocketDir(string owned)
    {
        _owned = owned;
        Path = TestTemp.CreatePrivateDirectory(System.IO.Path.Combine(owned, "s")).FullName;
    }

    /// <summary>The directory's full path.</summary>
    public string Path { get; }

    /// <summary>A new, empty private directory with a short path.</summary>
    public static ShortSocketDir Create(string prefix = "s")
    {
        if (OperatingSystem.IsWindows())
        {
            var dir = TestTempDir.Create(prefix);
            return new ShortSocketDir(dir.Path, dir);
        }
        var safe = new string(prefix.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(8).ToArray());
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtime) && System.IO.Path.IsPathRooted(runtime) && Directory.Exists(runtime))
        {
            try
            {
                SweepOnce(runtime);
                return new ShortSocketDir(TestTemp.CreateOwnedDirectory(runtime, $"{Prefix}{safe}-"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A runtime directory this process cannot write: the temp directory below.
            }
        }
        var temp = System.IO.Path.GetTempPath();
        SweepOnce(temp);
        return new ShortSocketDir(TestTemp.CreateOwnedDirectory(temp, $"{Prefix}{safe}-"));
    }

    private static void SweepOnce(string parent)
    {
        lock (SweepLock)
        {
            if (!Swept.Add(parent)) return;
        }
        TestTemp.SweepDeadOwnedDirectories(parent, Prefix);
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
            if (Directory.Exists(_owned)) Directory.Delete(_owned, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // still held (a socket a killed child bound): a later host's sweep takes it once this one is gone
        }
    }
}
