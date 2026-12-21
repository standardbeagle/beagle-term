using BeagleTerm.Utilities;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// Path settings of a test's own: the state directory (control.json) and the runtime directory (sockets) in a
/// private folder removed on dispose, so a ServiceContainer, ControlSocket or ControlSocketInfo in one test never
/// meets another test's, or the developer's real files (TestHygieneInvariantTests R7). Passed explicitly as
/// <c>paths:</c>: no process environment is changed, so tests using it run in parallel.
/// </summary>
public sealed class PrivatePaths : IDisposable
{
    public string Root { get; }
    public PathSettings Settings { get; }

    private PrivatePaths(string root)
    {
        Root = root;
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BEAGLE_STATE_DIR"] = Path.Combine(root, "state"),
            ["BEAGLE_RUNTIME_DIR"] = Path.Combine(root, "rt"),
        };
        Settings = PathSettings.Resolve(k => env.GetValueOrDefault(k), filePath: null, fileText: null,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    /// <summary>
    /// A fresh set. On Unix the folder sits directly in /tmp (0700): a socket path must fit 107 bytes, and a
    /// runner's TMPDIR can be deep enough that nothing under it does.
    /// </summary>
    public static PrivatePaths Create()
    {
        string root;
        if (OperatingSystem.IsWindows()) root = Directory.CreateTempSubdirectory("btpp").FullName;
        else
        {
            root = Path.Combine("/tmp", "btpp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return new PrivatePaths(root);
    }

    public static implicit operator PathSettings(PrivatePaths p) => p.Settings;

    private static readonly System.Collections.Concurrent.ConcurrentBag<PrivatePaths> Scratches = [];

    /// <summary>
    /// A fresh set for a call site with nowhere to dispose one (a field initializer, a one-line container), removed
    /// when the test process exits.
    /// </summary>
    public static PathSettings Scratch()
    {
        var p = Create();
        if (Scratches.IsEmpty) AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (var s in Scratches) s.Dispose(); };
        Scratches.Add(p);
        return p.Settings;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
