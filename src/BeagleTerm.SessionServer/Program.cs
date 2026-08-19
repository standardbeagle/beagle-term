using System.Reflection;
using System.Runtime.InteropServices;
using BeagleTerm.SessionServer;

// PS SDK is hosted outside pwsh.exe and needs PSHOME to locate its assemblies,
// format data files, and built-in modules. Set it to the app directory (where
// the embedded PS assemblies live) before any PS SDK code is loaded.
Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);

var mode = ParseMode(args);

return mode switch
{
    Mode.Daemon => await RunDaemonAsync(),
    Mode.Local => await RunLocalAsync(args),
    Mode.StopLocal => RunStopLocal(),
    Mode.Attach => await RunAttachAsync(),
    Mode.Run => await RunScriptAsync(args),
    Mode.Version => RunVersion(),
    Mode.HashDir => RunHashDir(args),
    Mode.Help => RunHelp(),
    _ => RunHelp()
};

static Mode ParseMode(string[] args)
{
    if (args.Length == 0)
        return Mode.Help;

    return args[0] switch
    {
        "--daemon" => Mode.Daemon,
        "--local" => Mode.Local,
        "--stop-local" => Mode.StopLocal,
        "--attach" => Mode.Attach,
        "--run" => Mode.Run,
        "--version" or "-v" => Mode.Version,
        "--hash-dir" => Mode.HashDir,
        "--help" or "-h" => Mode.Help,
        _ => Mode.Help
    };
}

static int RunVersion()
{
    var version = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
        ?? "unknown";
    Console.WriteLine($"beagle-session-server {version}");
    return 0;
}

/// <summary>
/// Prints the content hash of a payload directory — the value stale-server detection compares
/// against, written into the shipped .hash sidecar.
///
/// <para>
/// This mode exists so the build scripts do not reimplement it. There were three
/// implementations (build.sh, publish-windows.ps1, and this assembly) and all three were wrong
/// the same way, hashing BeagleTerm.SessionServer.dll alone out of a 296-file payload; when the
/// shell one was fixed the PowerShell one silently disagreed with it on the very next run.
/// A hash with more than one producer is a hash waiting to drift.
/// </para>
/// </summary>
static int RunHashDir(string[] args)
{
    if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
    {
        Console.Error.WriteLine("--hash-dir requires a directory");
        return 1;
    }

    var hash = BeagleTerm.Utilities.ServerVersionHash.ComputeDirectory(args[1]);
    if (hash is null)
    {
        Console.Error.WriteLine($"--hash-dir: not a directory: {args[1]}");
        return 1;
    }

    Console.Out.Write(hash);
    return 0;
}

static int RunHelp()
{
    Console.Error.WriteLine("Usage: workspace-server <mode>");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Modes:");
    Console.Error.WriteLine("  --daemon              Run as session daemon (listen on Unix socket)");
    Console.Error.WriteLine("  --local [--port <N>] [--idle-shutdown <secs>]  Run as local TCP server on 127.0.0.1");
    Console.Error.WriteLine("                        --idle-shutdown: exit after <secs> with no clients (orphan guard)");
    Console.Error.WriteLine("  --stop-local          Stop the persistent local daemon (tmux kill-server)");
    Console.Error.WriteLine("  --attach              Connect to running daemon (bridge stdin/stdout)");
    Console.Error.WriteLine("  --run <script> [--json]  Execute a PowerShell script and exit");
    Console.Error.WriteLine("  --version             Print version and exit");
    Console.Error.WriteLine("  --hash-dir <dir>      Print the deploy content hash of a payload directory");
    Console.Error.WriteLine("  --help                Show this help");
    return 1;
}

static async Task<int> RunDaemonAsync()
{
    // First line: forces ServerLog file creation so a crash during StartAsync leaves a
    // breadcrumb instead of LOG_MISSING (the live WSL/workspace failure mode).
    ServerLog.Log($"RunDaemonAsync boot pid={Environment.ProcessId} pshome={AppContext.BaseDirectory}");
    Console.Error.WriteLine($"daemon starting pid={Environment.ProcessId} pshome={AppContext.BaseDirectory}");
    Console.Error.Flush();
    var server = new SessionServer();

    await server.StartAsync();

    Console.Error.WriteLine(
        $"beagle-session-server listening on {server.SocketPath} (pid {Environment.ProcessId})");

    using var shutdownCts = new CancellationTokenSource();

    PosixSignalRegistration? sigterm = null;
    PosixSignalRegistration? sigint = null;

    try
    {
        sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ =>
        {
            Console.Error.WriteLine("Received SIGTERM, saving state...");
            server.SaveState();
            shutdownCts.Cancel();
        });
        sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ =>
        {
            Console.Error.WriteLine("Received SIGINT, saving state...");
            server.SaveState();
            shutdownCts.Cancel();
        });
    }
    catch (PlatformNotSupportedException)
    {
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            server.SaveState();
            shutdownCts.Cancel();
        };
    }

    try
    {
        await Task.Delay(Timeout.Infinite, shutdownCts.Token);
    }
    catch (OperationCanceledException)
    {
        // Expected on shutdown signal
    }

    Console.Error.WriteLine("Shutting down...");

    await server.DisposeAsync();

    sigterm?.Dispose();
    sigint?.Dispose();

    Console.Error.WriteLine("Session server stopped.");
    return 0;
}

static async Task<int> RunLocalAsync(string[] args)
{
    var port = 0;
    var portIdx = Array.IndexOf(args, "--port");
    if (portIdx >= 0 && portIdx + 1 < args.Length)
    {
        if (!int.TryParse(args[portIdx + 1], out port) || port < 0 || port > 65535)
        {
            Console.Error.WriteLine("Invalid port number.");
            return 1;
        }
    }

    // Optional idle self-shutdown: exit if no client connects for N seconds. Lets a persistent
    // daemon reap itself after a hard GUI crash, and keeps test daemons from lingering.
    var idleSeconds = 0;
    var idleIdx = Array.IndexOf(args, "--idle-shutdown");
    if (idleIdx >= 0 && idleIdx + 1 < args.Length)
    {
        // Fail loudly on a malformed value rather than silently defaulting to 0 (no timeout) — a
        // spawn-script typo must not quietly disable the orphan-reaping guard that this flag exists
        // to provide.
        if (!int.TryParse(args[idleIdx + 1], out idleSeconds) || idleSeconds < 0)
        {
            Console.Error.WriteLine("Invalid --idle-shutdown value (expected a non-negative integer).");
            return 1;
        }
    }

    var server = new SessionServer(port);
    await server.StartLocalAsync();

    // Print the bound socket path to stdout so the parent process can read it
    Console.WriteLine(server.LocalSocketPath);

    // Warm the PowerShell SDK in the background, off the critical path.
    //
    // Measured on Windows (tests/BeagleTerm.Tests/Perf/LocalStartupCostProbe.cs): bringing up the
    // first PowerShellHost in a process costs ~2-3s, of which ~1.5s is one-time — SDK assembly
    // load, JIT, the first runspace open, embedded ps-bash extraction. Every session after it in
    // the same daemon costs ~0.6s. That one-time cost used to land on the user's FIRST session,
    // i.e. exactly when they are watching, while the daemon sat idle having already answered on
    // the socket. Paying it here overlaps it with GUI and WebView2 startup instead.
    //
    // Deliberately here in Program rather than in SessionServer's constructor: the test suite
    // creates SessionServer instances constantly, and warming a runspace for each would add real
    // CPU to every one. Only the actual daemon warms.
    //
    // Best-effort and fully swallowed. A failure here must never affect serving — the health
    // probe and the first real session both still work, they are just cold again.
    WarmPowerShellInBackground();

    // Record socket path+pid to the well-known discovery file so a restarted GUI can RECONNECT to
    // this surviving daemon (tmux contract) instead of spawning a fresh one. Best-effort.
    try { BeagleTerm.Utilities.LocalServerDiscovery.Write(server.LocalSocketPath); }
    catch (Exception ex) { Console.Error.WriteLine($"Failed to write local discovery file: {ex.Message}"); }

    Console.Error.WriteLine(
        $"beagle-session-server (local) listening on {server.LocalSocketPath} (pid {Environment.ProcessId})");

    using var shutdownCts = new CancellationTokenSource();

    PosixSignalRegistration? sigterm = null;
    PosixSignalRegistration? sigint = null;

    try
    {
        sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => shutdownCts.Cancel());
        sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => shutdownCts.Cancel());
    }
    catch (PlatformNotSupportedException)
    {
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };
    }

    if (idleSeconds > 0)
        server.EnableIdleShutdown(TimeSpan.FromSeconds(idleSeconds), () => shutdownCts.Cancel());

    try
    {
        await Task.Delay(Timeout.Infinite, shutdownCts.Token);
    }
    catch (OperationCanceledException)
    {
        // Expected on shutdown signal
    }

    Console.Error.WriteLine("Shutting down...");
    // Remove the discovery entry so a restarted GUI doesn't try to reconnect to this
    // now-dead port (a stale entry is also guarded by the GUI's connect+health probe).
    BeagleTerm.Utilities.LocalServerDiscovery.Clear();
    await server.DisposeAsync();

    sigterm?.Dispose();
    sigint?.Dispose();

    Console.Error.WriteLine("Session server stopped.");
    return 0;
}

static int RunStopLocal()
{
    // Stops daemons in EVERY runtime namespace, not just this process's.
    //
    // The namespace is {TEMP}/beagle-term-{UID|UserName}, and an isolated E2E backend sets UID
    // to separate itself. A namespace-local stop therefore printed "No running local session
    // daemon" while a stale daemon was still live and still serving requests with pre-rebuild
    // code — which reads as "nothing to clean up" at exactly the wrong moment. The stale daemon
    // then presented as a code regression.
    var stopped = BeagleTerm.Utilities.LocalServerDiscovery.StopAll();

    if (stopped.Count == 0)
    {
        Console.WriteLine("No running local session daemon (checked all runtime namespaces).");
        return 0;
    }

    foreach (var ns in stopped)
        Console.WriteLine($"Local session daemon stopped: {ns}");

    return 0;
}

static async Task<int> RunAttachAsync()
{
    var socketPath = BeagleTerm.Utilities.SocketPathBuilder.Build("session-server");

    using var cts = new CancellationTokenSource();

    PosixSignalRegistration? sigterm = null;
    PosixSignalRegistration? sigint = null;

    try
    {
        sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => cts.Cancel());
        sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => cts.Cancel());
    }
    catch (PlatformNotSupportedException)
    {
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
    }

    var exitCode = await StdioBridge.RunAsync(socketPath, cts.Token);

    sigterm?.Dispose();
    sigint?.Dispose();

    return exitCode;
}

static async Task<int> RunScriptAsync(string[] args)
{
    // args[0] is "--run", args[1] is script path, rest are flags
    if (args.Length < 2)
    {
        Console.Error.WriteLine("Usage: workspace-server --run <script.ps1> [--json]");
        return 1;
    }

    var scriptPath = args[1];
    var jsonOutput = args.Skip(2).Any(a => a == "--json");

    return await ScriptRunner.RunAsync(scriptPath, jsonOutput);
}

/// <summary>
/// Opens and closes a PowerShell runspace on a background thread so the SDK's one-time cost is
/// already paid when the first session arrives.
///
/// <para>
/// A plain runspace open, not a full <c>PowerShellHost</c>: it captures the expensive part (SDK
/// assembly load, JIT, first-open cost — ~870ms of the ~1.5s one-time total measured on Windows)
/// without running module imports or profile sourcing, which can have side effects and which a
/// real session will do against its own configuration anyway.
/// </para>
/// <para>
/// Lowest thread priority so it never competes with an early real request, and every failure is
/// swallowed: this is an optimisation, and a daemon that cannot warm must still serve.
/// </para>
/// </summary>
static void WarmPowerShellInBackground()
{
    var thread = new Thread(() =>
    {
        try
        {
            using var rs = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
            rs.Open();
            rs.Close();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PowerShell prewarm skipped: {ex.GetType().Name}: {ex.Message}");
        }
    })
    {
        IsBackground = true,
        Priority = ThreadPriority.Lowest,
        Name = "ps-prewarm",
    };
    thread.Start();
}

enum Mode
{
    Daemon,
    Local,
    StopLocal,
    Attach,
    Run,
    Version,
    HashDir,
    Help
}
