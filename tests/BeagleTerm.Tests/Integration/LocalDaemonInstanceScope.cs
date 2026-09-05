using BeagleTerm.Utilities;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Gives one test its own <b>instance</b> — its own socket namespace, its own discovery file and
/// its own <c>sessions.db</c> — and guarantees that whatever daemon it started is stopped again.
///
/// <para>
/// <b>Why this has to exist.</b> <c>LocalSessionBridge.TryCreateAsync</c> is deliberately a
/// reconnect-or-spawn against a PERSISTENT daemon: it does not kill the server on dispose, because
/// surviving a client restart is the feature (the tmux contract). Called from a test with no
/// instance override, it therefore adopts — or spawns, and then leaves running — a daemon in the
/// DEVELOPER'S DEFAULT instance: the same discovery file, the same socket namespace and the same
/// <c>~/.config/beagleterm/sessions.db</c> as their real GUI and any live E2E backend. The
/// observed consequences were both halves of that: the suite finished with a real
/// <c>BeagleTerm.SessionServer.dll --local</c> still running (it inherits the test host's handles
/// and so held the runner's pipes open long after the last test, which reads as a hang), and while
/// it ran it was serving the developer's own instance.
/// </para>
///
/// <para>
/// <b>Both halves or neither.</b> <see cref="BeagleTermPaths"/> derives the database AND the socket
/// namespace from one instance name, so scoping a test is a single environment variable rather
/// than two flags that can disagree — see <c>AGENTS.md</c> § "Instance isolation is both halves or
/// neither". The name is short on purpose: it lands in a Unix socket path, and <c>sun_path</c> is a
/// hard budget that fails <c>bind()</c> rather than truncating.
/// </para>
///
/// <para>
/// <b>The variable is process-global, so the collection is serialized.</b>
/// <c>BeagleTermPaths.InstanceName</c> reads the environment on every access, so a sibling
/// collection running concurrently would observe this test's instance. Every class using this
/// scope belongs to <see cref="LocalDaemonCollection"/>, which sets
/// <c>DisableParallelization</c>; the prior value is restored on dispose either way.
/// </para>
/// </summary>
internal sealed class LocalDaemonInstanceScope : IDisposable
{
    /// <summary>
    /// An orphan guard, not the teardown. If the test host dies between spawning a daemon and
    /// running <see cref="Dispose"/> — a crash, a Ctrl+C, a killed runner — nothing gets to run
    /// the graceful stop, and without this the daemon would outlive the run exactly as before.
    /// Comfortably longer than any single test here, so it never fires during one.
    /// </summary>
    private const int IdleShutdownSeconds = 120;

    private readonly ITestOutputHelper? _output;
    private readonly string? _priorInstance;
    private readonly string? _priorIdleShutdown;
    private readonly string _runtimeDir;
    private int _disposed;

    /// <summary>The normalised instance name this scope owns. Nothing else on the machine uses it.</summary>
    public string InstanceName { get; }

    private LocalDaemonInstanceScope(string instanceName, string? priorInstance,
        string? priorIdleShutdown, string runtimeDir, ITestOutputHelper? output)
    {
        InstanceName = instanceName;
        _priorInstance = priorInstance;
        _priorIdleShutdown = priorIdleShutdown;
        _runtimeDir = runtimeDir;
        _output = output;
    }

    /// <summary>
    /// Moves this process into a fresh, unused instance. Call once per test (xunit builds a new
    /// class instance per test, so an <c>IAsyncLifetime</c> pair gives exactly that).
    /// </summary>
    public static LocalDaemonInstanceScope Enter(ITestOutputHelper? output = null)
    {
        var priorInstance = Environment.GetEnvironmentVariable(BeagleTermPaths.InstanceVariable);
        var priorIdle = Environment.GetEnvironmentVariable("BEAGLE_LOCAL_IDLE_SHUTDOWN_SECONDS");

        // 8 chars: unique enough that two runs never collide, short enough to leave the socket
        // path well inside its budget on a long TEMP or a long user name.
        var name = BeagleTermPaths.Normalize($"t{Guid.NewGuid():N}"[..8]);

        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, name);
        Environment.SetEnvironmentVariable("BEAGLE_LOCAL_IDLE_SHUTDOWN_SECONDS",
            IdleShutdownSeconds.ToString());

        // Resolved AFTER the variable is set, and remembered: teardown restores the variable
        // before it cleans up, and the paths must still name this scope's namespace.
        var runtimeDir = Path.GetDirectoryName(LocalServerDiscovery.FilePath)!;

        output?.WriteLine($"[instance] {name} -> socket ns {runtimeDir}, " +
            $"db {BeagleTermPaths.SessionDatabasePathFor(name)}");

        return new LocalDaemonInstanceScope(name, priorInstance, priorIdle, runtimeDir, output);
    }

    /// <summary>
    /// Stops this instance's daemon and restores the environment. Safe to call twice, and it
    /// never throws: it runs from a test teardown that must not turn a real failure into a
    /// teardown failure.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        try
        {
            StopOwnDaemon();
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, _priorInstance);
            Environment.SetEnvironmentVariable("BEAGLE_LOCAL_IDLE_SHUTDOWN_SECONDS", _priorIdleShutdown);
            CleanUpInstanceFiles();
        }
    }

    /// <summary>
    /// The graceful stop: <see cref="LocalServerDiscovery.StopAll"/> asks the daemon for
    /// <c>server.shutdown</c> and only kills it if it does not go.
    ///
    /// <para>
    /// <b>Scoped, never <c>allInstances: true</c>.</b> That flag enumerates and stops every
    /// sibling namespace on the machine — the developer's own daemon and every terminal in it.
    /// Reaching across the isolation boundary is the failure this whole file exists to prevent,
    /// so the scope stays at the default and the instance variable is still set to ours when it
    /// runs.
    /// </para>
    /// </summary>
    private void StopOwnDaemon()
    {
        try
        {
            var stopped = LocalServerDiscovery.StopAll(
                reason: $"test teardown for instance {InstanceName}",
                log: m => _output?.WriteLine($"[instance] {m}"));

            foreach (var entry in stopped)
            {
                _output?.WriteLine($"[instance] stopped daemon pid {entry.Pid} in {entry.Namespace} " +
                    (entry.Graceful ? "(graceful)" : "(KILLED — it did not answer server.shutdown)"));
            }

            // Said out loud rather than assumed: if anything is still live in our own namespace
            // after the stop, the run is about to leak a daemon and the reason belongs in the log
            // of the test that leaked it, not in someone's process list a week later.
            foreach (var survivor in LocalServerDiscovery.FindAll())
            {
                _output?.WriteLine($"[instance] WARNING: daemon pid {survivor.Endpoint.Pid} " +
                    $"survived teardown in {survivor.Namespace}");
            }
        }
        catch (Exception ex)
        {
            _output?.WriteLine($"[instance] teardown stop failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes the two directories this instance owns. Guarded on the instance suffix being
    /// non-empty, so a scope that somehow ended up on the default instance can never delete the
    /// developer's runtime namespace or their <c>~/.config/beagleterm</c>.
    /// </summary>
    private void CleanUpInstanceFiles()
    {
        var dataDir = BeagleTermPaths.DataDirectoryFor(InstanceName);
        if (!string.Equals(dataDir, BeagleTermPaths.ConfigRoot, StringComparison.OrdinalIgnoreCase))
            TryDelete(dataDir);

        // The runtime namespace is only ours if the name is actually in it.
        if (_runtimeDir.EndsWith($"-{InstanceName}", StringComparison.OrdinalIgnoreCase)
            || _runtimeDir.EndsWith($"beagle-term-{InstanceName}", StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(_runtimeDir);
        }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* best effort — the daemon is stopped either way */ }
    }
}
