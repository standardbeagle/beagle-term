using BeagleTerm.Utilities;

namespace BeagleTerm.Tests;

/// <summary>
/// A test's own directory for cases that bind Unix sockets, or compare natural socket names, under it:
/// a random 0700 directory removed on <see cref="Dispose"/>, like <see cref="TestTempDir"/>, but placed
/// where a socket path stays short. A socket path is bounded (sun_path, 108 bytes; the product's budget
/// is 100), and the run's temp root can eat most of that by itself: under fleet-run it is
/// <c>/tmp/fr.XXXXXX/t/tman-XXXXXX/t/beagle-run-th-&lt;random&gt;/</c>, and a CI runner's own temp directory
/// is 23 bytes on Windows and 47 on Linux before the run adds anything. The socket-bearing tests failed there on
/// nothing but the machine's temp path.
///
/// <para>So on Unix it goes in the user's runtime directory (<c>$XDG_RUNTIME_DIR</c>, e.g. <c>/run/user/1000</c>)
/// when there is one: private to the user, short, and the place sockets belong. Without one (macOS, a CI runner)
/// or on Windows, it goes directly in the temp directory, never under the deep run root. A Unix temp directory
/// can itself be too long (a runner's, macOS's): then <c>/tmp</c>, which is where the product's own endpoints fit
/// (<see cref="HasRoom"/>). Either is shared, so what is made there is one randomly named directory of this
/// process's, mode 0700 on Unix. It adds <see cref="AddedLength"/> characters, whatever the test calls it.
/// Windows has no shorter place to go: a temp directory over 53 bytes (a redirected profile) leaves no room for a socket.</para>
///
/// <para>Either way it is a <c>btt-*</c> directory carrying an <c>owner.json</c> (pid, start time, machine), and
/// <see cref="Path"/> is the empty <c>s</c> inside it, so a test that lists its directory sees only what it made.
/// A test host the runner kills never runs <see cref="Dispose"/>, so the first <see cref="Create"/> in
/// each host sweeps the <c>btt-*</c> directories whose owner is provably gone, and no others: the directory is
/// shared, so one that names no owner is not known to be ours (<see cref="TestTemp.SweepDeadOwnedDirectories"/>). Nothing else empties a runtime directory before logout.</para>
/// </summary>
public sealed class ShortSocketDir : IDisposable
{
    internal const string Prefix = "btt-";

    private static readonly object SweepLock = new();
    private static readonly HashSet<string> Swept = new(StringComparer.Ordinal);

    /// <summary>
    /// The most <see cref="Path"/> is longer than the directory it was made in: a separator, the prefix, the random
    /// part, and <c>/s</c>.
    /// </summary>
    internal static readonly int AddedLength = 1 + Prefix.Length + TestTemp.RandomLength + 2;

    /// <summary>
    /// True when a directory made in <paramref name="parent"/> on Unix is short enough for the longest thing a test puts
    /// under one: <c>&lt;dir&gt;/run/rt</c>, the private directory for a process's runtime endpoints under a runtime root.
    /// </summary>
    internal static bool HasRoom(string parent) =>
        RuntimeTempDirectory.Fits(parent.TrimEnd('/') + new string('x', AddedLength) + "/run/" + RuntimeTempDirectory.DirName);

    private readonly string _owned;
    private int _disposed;

    /// <summary>The empty, private <c>s</c> inside an owned <c>btt-*</c> directory.</summary>
    private ShortSocketDir(string owned)
    {
        _owned = owned;
        Path = TestTemp.CreatePrivateDirectory(System.IO.Path.Combine(owned, "s")).FullName;
    }

    /// <summary>The directory's full path.</summary>
    public string Path { get; }

    /// <summary>
    /// A new, empty private directory with a short path. <paramref name="label"/> only helps a reader of a leftover:
    /// it is in the <c>owner.json</c>, not in the path, where it would cost a socket its room.
    /// </summary>
    public static ShortSocketDir Create(string label = "s")
    {
        // Made on first use, in the temp directory of that moment. The tests that take a short directory often point the
        // temp directory at it next, and a run root made in there would go away with it.
        _ = TestTemp.Root;
        var runtime = OperatingSystem.IsWindows() ? null : Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtime) && System.IO.Path.IsPathRooted(runtime) && HasRoom(runtime) && Directory.Exists(runtime))
        {
            try
            {
                SweepOnce(runtime);
                return new ShortSocketDir(TestTemp.CreateOwnedDirectory(runtime, Prefix, label));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A runtime directory this process cannot write: the temp directory below.
            }
        }
        var temp = System.IO.Path.GetTempPath();
        if (!OperatingSystem.IsWindows() && !HasRoom(temp)) temp = "/tmp";
        SweepOnce(temp);
        return new ShortSocketDir(TestTemp.CreateOwnedDirectory(temp, Prefix, label));
    }

    private static void SweepOnce(string parent)
    {
        lock (SweepLock)
        {
            if (!Swept.Add(parent)) return;
        }
        TestTemp.SweepDeadOwnedDirectories(parent, Prefix, onlyProvenDead: true);
    }

    /// <summary>A path inside the directory (not created).</summary>
    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public static implicit operator string(ShortSocketDir dir) => dir.Path;

    public override string ToString() => Path;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // Still held after that (a socket a killed child bound): a later host's sweep takes it once this one is gone.
        // The contents first: without its owner.json, a directory only half removed would be nobody's to sweep.
        if (TestTemp.TryDelete(Path)) TestTemp.TryDelete(_owned);
    }
}
