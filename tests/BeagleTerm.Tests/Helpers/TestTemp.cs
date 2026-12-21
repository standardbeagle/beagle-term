using System.Diagnostics;
using System.Text.Json;

namespace BeagleTerm.Tests;

/// <summary>
/// Where the suite's own throwaway files go: the run's temp root, never the bare temp directory.
///
/// <para>
/// <c>scripts/run-tests.ps1</c> creates <c>&lt;temp&gt;/beagle-run-&lt;runId&gt;/</c> for each run,
/// passes it as <c>BEAGLE_TEST_TEMP_ROOT</c>, and removes it when the run ends, pass or fail. A test
/// host started some other way (a raw <c>dotnet test</c>, an IDE) makes its own
/// <c>beagle-run-testhost-&lt;pid&gt;-&lt;random&gt;</c> — created exclusively (mkdtemp), so a name planted
/// or left behind is never adopted — with the same <c>owner.json</c> (pid, process start time, machine), and
/// removes it at exit. If that root cannot be made, every test that asks for disk fails saying so: there is
/// no silent fall-back to the bare temp directory. That exit does not always run: a test host the runner kills, or
/// one that does not finish exiting before vstest gives up on it, keeps its root, and the CI Linux jobs
/// left one per job in the runners' shared /tmp. So each test host also sweeps, at start, the
/// <c>beagle-run-testhost-*</c> roots whose owner is provably gone (<see cref="SweepDeadTestHostRoots"/>,
/// the rule <c>scripts/run-temp.ps1</c> applies to every run root), and a wrapped run's sweep takes the rest.
/// Before this, <see cref="TempStore"/> alone left ~500 <c>beagle-test-*.db</c> files per day on a
/// Windows box, which does not empty its temp directory on its own.
/// </para>
///
/// <para>
/// TEMP itself is not redirected: socket paths and local daemon discovery are derived from it, and
/// a daemon a test starts must be findable where every other process looks.
/// </para>
/// </summary>
internal static class TestTemp
{
    internal const string RootEnvVar = "BEAGLE_TEST_TEMP_ROOT";
    internal const string TestHostPrefix = "beagle-run-testhost-";

    /// <summary>A root with no owner that can be checked (unreadable owner.json, another machine's) is left this long.</summary>
    private static readonly TimeSpan UnownedMaxAge = TimeSpan.FromHours(24);

    private static readonly Lazy<string> RootValue = new(Resolve);

    /// <summary>The directory new temp files and directories go in.</summary>
    public static string Root => RootValue.Value;

    /// <summary>A path under <see cref="Root"/> that does not exist yet.</summary>
    public static string NewPath(string prefix, string extension = "")
        => Path.Combine(Root, $"{prefix}{Guid.NewGuid():N}{extension}");

    /// <summary>A new, empty directory under <see cref="Root"/>, readable by this user only.</summary>
    public static DirectoryInfo CreateSubdirectory(string prefix) => CreatePrivateDirectory(NewPath(prefix));

    /// <summary>Creates <paramref name="path"/> (and its parents) with mode 0700 on Unix.</summary>
    internal static DirectoryInfo CreatePrivateDirectory(string path) => OperatingSystem.IsWindows()
        ? Directory.CreateDirectory(path)
        : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    private static string Resolve()
    {
        var given = Environment.GetEnvironmentVariable(RootEnvVar);
        if (!string.IsNullOrWhiteSpace(given) && Directory.Exists(given)) return given;

        string root;
        try
        {
            var shared = Path.GetTempPath();
            SweepDeadOwnedDirectories(shared, TestHostPrefix);
            root = CreateOwnedDirectory(shared, $"{TestHostPrefix}{Environment.ProcessId}-");
        }
        catch (Exception ex)
        {
            // Never fall back to the bare temp directory: every file the suite makes would land in the
            // shared directory R9 keeps tests out of, silently. Every test that asks for disk fails on this
            // instead (Lazy keeps the exception), naming why.
            var message = $"TestTemp: could not create this test host's private temp root under {Path.GetTempPath()}: " +
                          $"{ex.GetType().Name}: {ex.Message}. Set {RootEnvVar} to a writable directory.";
            Console.Error.WriteLine(message);
            throw new InvalidOperationException(message, ex);
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            // Best effort: a file still open stays, and the next host's sweep takes it.
            try { Directory.Delete(root, recursive: true); } catch { }
        };
        return root;
    }

    /// <summary>
    /// A new directory under <paramref name="parent"/> named <paramref name="prefix"/> plus a random suffix,
    /// readable by this user only, with an <c>owner.json</c> (pid, start time, machine) so
    /// <see cref="SweepDeadOwnedDirectories"/> can tell when it is a leftover. In the shared temp directory the
    /// create is exclusive (mkdtemp: a name that exists — another user's, planted, an earlier process's — is
    /// never reused); elsewhere (the user's own runtime directory) a fresh random name is taken. Either way the
    /// result is checked: a real directory, not a link, mode 0700.
    /// </summary>
    internal static string CreateOwnedDirectory(string parent, string prefix)
    {
        string path;
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.Ordinal))
        {
            path = Directory.CreateTempSubdirectory(prefix).FullName;
        }
        else
        {
            do path = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N")[..8]);
            while (Directory.Exists(path));
            CreatePrivateDirectory(path);
        }
        var info = new DirectoryInfo(path);
        if (info.LinkTarget is not null)
            throw new IOException($"{path} is a link, not a directory this process made");
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (File.GetUnixFileMode(path) != ownerOnly) File.SetUnixFileMode(path, ownerOnly);   // fails unless ours
        }
        using var self = Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(path, "owner.json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId,
            startTicks = self.StartTime.ToUniversalTime().Ticks,
            start = self.StartTime.ToUniversalTime().ToString("o"),
            machine = Environment.MachineName,
            runId = $"testhost-{Environment.ProcessId}",
            kind = "testhost",
            createdAt = DateTime.UtcNow.ToString("o"),
        }));
        return path;
    }

    /// <summary>The test-host roots of <paramref name="tempDir"/>: see <see cref="SweepDeadOwnedDirectories"/>.</summary>
    internal static int SweepDeadTestHostRoots(string tempDir) => SweepDeadOwnedDirectories(tempDir, TestHostPrefix);

    /// <summary>
    /// Removes the directories named <paramref name="prefix"/>* under <paramref name="tempDir"/> whose owner
    /// (<c>owner.json</c>, written by <see cref="CreateOwnedDirectory"/>) is provably gone: its pid has no
    /// process, or belongs to a process started at another time (a reused pid — this process's own pid
    /// included, when an earlier process with it left one). A directory whose owner cannot be checked is
    /// removed only past <see cref="UnownedMaxAge"/>. Never a live owner's. Returns how many were removed.
    /// </summary>
    internal static int SweepDeadOwnedDirectories(string tempDir, string prefix)
    {
        var removed = 0;
        IEnumerable<string> roots;
        try { roots = Directory.EnumerateDirectories(tempDir, prefix + "*").ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        foreach (var root in roots)
        {
            var state = OwnerStateOf(root);
            var stale = state == OwnerState.Dead
                || (state == OwnerState.Unknown && IsOlderThan(root, UnownedMaxAge));
            if (!stale) continue;
            try
            {
                Directory.Delete(root, recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: a later sweep */ }
        }
        return removed;
    }

    internal enum OwnerState { Alive, Dead, Unknown }

    /// <summary>The owner rule of <c>scripts/run-temp.ps1</c> (Get-RunTempOwnerState): pid + start time on this machine.</summary>
    internal static OwnerState OwnerStateOf(string root)
    {
        int pid;
        long? startTicks;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "owner.json")));
            var o = doc.RootElement;
            if (!o.TryGetProperty("pid", out var p) || !p.TryGetInt32(out pid)) return OwnerState.Unknown;
            if (!o.TryGetProperty("machine", out var m) || m.GetString() != Environment.MachineName) return OwnerState.Unknown;
            startTicks = o.TryGetProperty("startTicks", out var t) && t.TryGetInt64(out var ticks) ? ticks : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return OwnerState.Unknown;
        }
        // No shortcut for this process's own pid: a leftover of an earlier process that had the same pid is
        // told apart by its start time below.
        DateTime started;
        try
        {
            using var process = Process.GetProcessById(pid);
            started = process.StartTime.ToUniversalTime();
        }
        catch (ArgumentException) { return OwnerState.Dead; }            // no such process
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return OwnerState.Unknown;                                  // alive, but its start cannot be read
        }
        if (startTicks is null) return OwnerState.Unknown;
        // Whole seconds of slack: some platforms report the start time rounded.
        return Math.Abs((started.Ticks - startTicks.Value) / (double)TimeSpan.TicksPerSecond) <= 2 ? OwnerState.Alive : OwnerState.Dead;
    }

    private static bool IsOlderThan(string dir, TimeSpan age)
    {
        try { return DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) > age; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>
/// A test's own directory: a random name under the run's temp root (<see cref="TestTemp.Root"/>), mode 0700
/// on Unix, removed with everything in it on <see cref="Dispose"/>, which runs whether the test passed or
/// failed. Every test that needs disk takes one, and keeps every file, directory and Unix socket it makes
/// inside it: no fixed name, no listing, glob or socket in the shared temp directory (R9 in
/// <c>.claude/rules/test-hygiene.md</c>).
///
/// <code>
/// using var dir = TestTempDir.Create("ctl");          // one test
/// private readonly TestTempDir _dir = TestTempDir.Create("store");   // a class: dispose it in Dispose()
/// var db = dir.File("sessions.db");
/// </code>
///
/// <para>A Unix socket path is bounded (sun_path, 108 bytes). The run root plus a 12-character name keeps
/// a socket a few dozen bytes past the temp directory; a product socket under it goes through
/// <c>SocketPathBuilder</c>, whose fallbacks shorten what does not fit.</para>
/// </summary>
public sealed class TestTempDir : IDisposable
{
    private int _disposed;

    private TestTempDir(string path) => Path = path;

    /// <summary>The directory's full path.</summary>
    public string Path { get; }

    /// <summary>A new, empty private directory. <paramref name="prefix"/> only helps a reader of a leftover.</summary>
    public static TestTempDir Create(string prefix = "t")
    {
        var safe = new string(prefix.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(16).ToArray());
        // 12 hex digits: random enough, short enough to leave room for a socket name under it.
        string path;
        do path = System.IO.Path.Combine(TestTemp.Root, $"{safe}-{Guid.NewGuid().ToString("N")[..12]}");
        while (System.IO.Directory.Exists(path));
        TestTemp.CreatePrivateDirectory(path);
        return new TestTempDir(path);
    }

    /// <summary>A path inside the directory (not created).</summary>
    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    /// <summary>A subdirectory, created.</summary>
    public string Directory(params string[] parts) => System.IO.Directory.CreateDirectory(File(parts)).FullName;

    public static implicit operator string(TestTempDir dir) => dir.Path;

    public override string ToString() => Path;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (System.IO.Directory.Exists(Path)) System.IO.Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
            {
                // Windows: a handle a child process or the indexer still holds is released moments later.
                Thread.Sleep(100 * (attempt + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // still held: the run root's removal (or the next host's sweep) takes it
            }
        }
    }
}
