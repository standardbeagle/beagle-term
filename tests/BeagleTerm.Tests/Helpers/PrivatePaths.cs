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
    private readonly ShortSocketDir _dir;

    public string Root => _dir.Path;
    public PathSettings Settings { get; }

    private PrivatePaths(ShortSocketDir dir)
    {
        _dir = dir;
        var root = dir.Path;
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BEAGLE_STATE_DIR"] = Path.Combine(root, "state"),
            ["BEAGLE_RUNTIME_DIR"] = Path.Combine(root, "rt"),
        };
        Settings = PathSettings.Resolve(k => env.GetValueOrDefault(k), filePath: null, fileText: null,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    /// <summary>
    /// A fresh set, in a <see cref="ShortSocketDir"/>: a socket path must fit 107 bytes, and a runner's TMPDIR can be
    /// deep enough that nothing under the run root does. A killed test host's sets are swept by the next host.
    /// </summary>
    public static PrivatePaths Create() => new(ShortSocketDir.Create("pp"));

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

    public void Dispose() => _dir.Dispose();
}
