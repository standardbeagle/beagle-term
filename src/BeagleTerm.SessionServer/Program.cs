using System.Reflection;
using System.Runtime.InteropServices;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;

// Launcher mode first, before anything else runs: a session runspace started this executable in
// place of a native command so that command gets the session's environment
// (SessionEnvironmentLauncher). It must not set PSHOME, log, or load the PowerShell SDK.
if (SessionEnvironmentLauncher.TryRun(args, out var launcherExitCode))
    return launcherExitCode;

// Out of the install directory (never in launcher mode above, which runs a command in the session's directory): every
// shell and process this daemon starts inherits its working directory, and one inside the install pins it.
LaunchDirectory.LeaveInstallDirectory();

// PowerShell is configured by the modes that host it (ConfigurePowerShellSdk), not here: an
// `--attach` relay — one per WSL/SSH bridge, alive as long as it — is a byte pump, and touching
// PowerShellHost at the top level ran its static initialisation in every one of them.
var mode = ParseMode(args);

return mode switch
{
    Mode.Daemon => await RunDaemonAsync(args),
    Mode.Local => await RunLocalAsync(args),
    Mode.StopLocal => RunStopLocal(args),
    Mode.Upgrade => await BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeClient.RunAsync(args),
    Mode.Attach => await RunAttachAsync(),
    Mode.TcpRelay => await RunTcpRelayAsync(args),
    Mode.Run => await RunScriptAsync(args),
    Mode.PsHost => await RunPsHostAsync(args),
    Mode.RemoteHost => await RunRemoteHostAsync(args),
    Mode.Version => RunVersion(),
    Mode.HashDir => RunHashDir(args),
    Mode.ListDir => RunListDir(args),
    Mode.WritePsBash => RunWritePsBash(args),
    Mode.Paths => RunPaths(),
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
        "--upgrade-daemon" => Mode.Upgrade,
        "--attach" => Mode.Attach,
        BeagleTerm.Utilities.TcpRelayHandshake.Mode => Mode.TcpRelay,
        "--run" => Mode.Run,
        BeagleTerm.SessionServer.RunspaceHost.RunspaceHostProtocol.Mode => Mode.PsHost,
        BeagleTerm.SessionServer.RemoteTerminals.RemoteHolderMain.Mode => Mode.RemoteHost,
        "--version" or "-v" => Mode.Version,
        "--hash-dir" => Mode.HashDir,
        "--list-dir" => Mode.ListDir,
        "--write-psbash" => Mode.WritePsBash,
        "--paths" => Mode.Paths,
        "--help" or "-h" => Mode.Help,
        _ => Mode.Help
    };
}

// For the release scripts: ps-bash's module as files of the install, where they are signed with it.
static int RunWritePsBash(string[] args)
{
    if (args.Length < 2 || !Directory.Exists(args[1]))
    {
        Console.Error.WriteLine("usage: --write-psbash <app folder>");
        return 2;
    }
    var written = BeagleTerm.PowerShell.ShippedPsBashModule.WriteTo(args[1]);
    Console.WriteLine($"{written} files of the ps-bash module");
    return 0;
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

/// <summary>Prints the files of a payload directory with their sizes: the .list a package carries beside the archive.</summary>
static int RunListDir(string[] args)
{
    if (args.Length < 2 || !Directory.Exists(args[1]))
    {
        Console.Error.WriteLine("usage: --list-dir <payload folder>");
        return 1;
    }
    Console.Out.Write(BeagleTerm.Utilities.ServerDeployment.ListDirectory(args[1]));
    return 0;
}

/// <summary>
/// Prints every location this instance uses and the source of each (a variable, a
/// <c>paths.conf</c> line, or the default), plus any settings line that was ignored and why.
/// The answer to "where did it put that?" from the code that decides it — see PathSettings.
/// </summary>
static int RunPaths()
{
    var settings = BeagleTerm.Utilities.PathSettings.Current;
    foreach (var (name, path, source) in BeagleTerm.Utilities.BeagleTermPaths.Describe(settings))
        Console.WriteLine($"{name,-14} {path}  [{source}]");
    foreach (var problem in settings.Problems)
        Console.WriteLine($"ignored        {problem}");
    Console.WriteLine();
    Console.WriteLine("Settings (environment variable, or key in the settings file):");
    foreach (var info in BeagleTerm.Utilities.PathSettings.All)
        Console.WriteLine($"  {info.Variable,-22} {info.Key,-12} {info.Description}");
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
    Console.Error.WriteLine("  --stop-local [--all-instances] [--live-first]  Stop the persistent local daemon (tmux kill-server); --live-first upgrades it to this build without ending a terminal where it can");
    Console.Error.WriteLine("  --upgrade-daemon [--local] [--to <cmd...>]  Replace the running daemon with this build (or <cmd>) without ending a terminal");
    Console.Error.WriteLine("                        Graceful (server.shutdown) first, kill only if it does not go.");
    Console.Error.WriteLine("                        --all-instances: also stop daemons in OTHER instances' namespaces");
    Console.Error.WriteLine("                        --only-pids 1,2: stop only daemons recorded with these pids");
    Console.Error.WriteLine("                        The daemon first warns every terminal (a mailbox note, server.shutdownPending) and waits");
    Console.Error.WriteLine("                        until none is working or --grace <secs> (default 30) passes.");
    Console.Error.WriteLine("                        --immediately: no warning, stop now (the force behaviour).");
    Console.Error.WriteLine("  --attach              Connect to running daemon (bridge stdin/stdout)");
    Console.Error.WriteLine("  --tcp-relay <port>    Relay stdin/stdout to localhost:<port> (a forward where sshd refuses TCP forwarding)");
    Console.Error.WriteLine("  --run <script> [--json]  Execute a PowerShell script and exit");
    Console.Error.WriteLine("  --version             Print version and exit");
    Console.Error.WriteLine("  --hash-dir <dir>      Print the deploy content hash of a payload directory");
    Console.Error.WriteLine("  --list-dir <dir>      Print the files of a payload directory with their sizes");
    Console.Error.WriteLine("  --paths               Print every location this instance uses, and where each came from");
    Console.Error.WriteLine("  --help                Show this help");
    return 1;
}

/// <summary>
/// Prepares this process to host the PowerShell SDK. Every mode that can reach an SDK call —
/// <c>--daemon</c>, <c>--local</c>, <c>--run</c> — calls it FIRST; the others (<c>--attach</c>,
/// <c>--stop-local</c>, <c>--version</c>, <c>--hash-dir</c>, <c>--list-dir</c>, help) never do, so they pay none of
/// its static initialisation.
/// <para>
/// A method of its own, not inlined into each mode, so a mode's own body never names
/// <see cref="PowerShellHost"/> before PSHOME is set.
/// </para>
/// </summary>
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static void ConfigurePowerShellSdk()
{
    // PS SDK is hosted outside pwsh.exe and needs PSHOME to locate its assemblies,
    // format data files, and built-in modules. Set it to the app directory (where
    // the embedded PS assemblies live) before any PS SDK code is loaded.
    Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);

    // What the SDK writes to syslog, decided before the SDK reads its config (PowerShellLogging says the rule).
    ServerLog.Log(BeagleTerm.Core.PowerShell.PowerShellLogging.ApplyForThisProcess(), "PowerShellLogging");

    // Route PowerShellHost's construction timings into the daemon log. Session construction is the
    // slowest operation this process performs and almost all of it happens inside that constructor,
    // so the breakdown has to be visible in the log a user can actually send us.
    PowerShellHost.StageLogger = m => ServerLog.Log(m, "PowerShellHost");
    BeagleTerm.Utilities.PrivateDirectory.Warn = m => ServerLog.Log(m);
}

/// <summary>
/// The emulator's notes on sequences it does not handle (<see cref="XTerm.XTermTrace"/>) go to the daemon log when
/// <c>BEAGLE_XTERM_TRACE=1</c>, and nowhere otherwise. They were <c>Debug.WriteLine</c>, which a Debug build on Unix
/// sends to syslog.
/// </summary>
static void ConfigureEmulatorTrace()
{
    if (Environment.GetEnvironmentVariable("BEAGLE_XTERM_TRACE") == "1")
        XTerm.XTermTrace.Sink = m => ServerLog.Log(m, "XTerm");
}

/// <summary>
/// <c>--ps-host</c>: one PowerShell session's runspace host (docs/design/live-upgrade.md §11), started by a
/// daemon from a content-addressed copy of this build. PowerShell is configured first, as in every mode
/// that hosts it; the rest is <see cref="BeagleTerm.SessionServer.RunspaceHost.RunspaceHostMain"/>.
/// </summary>
static Task<int> RunPsHostAsync(string[] args)
{
    // PSHOME first, as in every mode that hosts PowerShell: RuntimeTempAdoption runs the SDK's
    // pipe-server static constructor (TurnOffPowerShellHostPipe), which loads the SDK.
    ConfigurePowerShellSdk();
    // The daemon gave this its own launch settings back (RunspaceHostLauncher); the session's
    // commands must not inherit them. The user's TMPDIR comes back (RuntimeTempAdoption).
    RuntimeTempAdoption.AtStartup(PathSettings.Current);
    DaemonLaunchEnvironment.RemoveFromProcess();
    return BeagleTerm.SessionServer.RunspaceHost.RunspaceHostMain.RunAsync(args);
}

/// <summary>
/// <c>--remote-host</c>: holds the terminals of one PowerShell remoting connection, so that they outlive the daemon that opened
/// them. Set up as a runspace host is; the rest is <see cref="BeagleTerm.SessionServer.RemoteTerminals.RemoteHolderMain"/>.
/// </summary>
static Task<int> RunRemoteHostAsync(string[] args)
{
    ConfigurePowerShellSdk();
    RuntimeTempAdoption.AtStartup(PathSettings.Current);
    DaemonLaunchEnvironment.RemoveFromProcess();
    return BeagleTerm.SessionServer.RemoteTerminals.RemoteHolderMain.RunAsync(args);
}

// The PTY host (docs/design/live-upgrade.md §10): where this daemon's terminals live, so they outlive it. What a
// crashed predecessor left there is taken over once this daemon has its socket (SessionServer.RecoverFromCrashAsync).
static void ConfigurePtyHost() =>
    BeagleTerm.SessionServer.PtyHost.PtyHostRouting.Configure(BeagleTerm.SessionServer.PtyHost.PtyHostRouting.FromEnvironment());

// Terminals on other computers that the last session server left in their holders. WSMan, which they need, is Windows' own.
static Func<IReadOnlyList<string>>? RemoteHolderLookup() =>
    OperatingSystem.IsWindows() ? BeagleTerm.SessionServer.RemoteTerminals.RemoteHolderLauncher.Running : null;

// What stopped a session server from starting: its data folder, its database, its socket path. Said in the log and on
// stderr, where whoever started it reads why, and as an exit code of its own. Left to the runtime it was an abort (134):
// a core dump and a crash report for a setting to change, once for every try of a window that keeps trying. A session
// server that fails once it serves still crashes, with its dump.
const int StartFailedExitCode = 5;
static int StartFailed(Exception ex)
{
    // The tag names the cause for a window on another computer, which shows nothing else of this text.
    var tag = ex is BeagleTerm.Store.StoreUnavailableException store ? store.LogTag + " " : "";
    ServerLog.Log($"daemon start failed: {tag}{ex}");
    Console.Error.WriteLine($"The session server could not start: {tag}{ex.GetType().FullName}: {ex.Message}");
    return StartFailedExitCode;
}

// Another server serves the socket, found before this one had anything to bind: as at the bind, not a failure.
static int StartRefused(SocketInUseException ex)
{
    ServerLog.Log($"daemon start refused: {ex.Message}");
    Console.Error.WriteLine(ex.Message);
    return 3;
}

static async Task<int> RunDaemonAsync(string[] args)
{
    ConfigurePowerShellSdk();
    // Outside every user project (LaunchDirectory.ForDaemon): the launch already put it there; this
    // covers a launcher that did not.
    LaunchDirectory.EnterDaemonDirectory();
    // Before the first await, so the main thread does it (see ProcessTitle): a low-memory killer
    // matching `dotnet` — what builds are called — must be able to tell this process apart.
    ProcessTitle.Set(ProcessTitle.Daemon);
    SessionServer.LaunchArgs = args;

    // First line: forces ServerLog file creation so a crash during StartAsync leaves a
    // breadcrumb instead of LOG_MISSING (the live WSL/workspace failure mode).
    ServerLog.Log($"RunDaemonAsync boot pid={Environment.ProcessId} pshome={AppContext.BaseDirectory}");
    BeagleTerm.Core.Utilities.CoreLog.Sink = (category, message) => ServerLog.Log(message, category);
    if (ProcessTitle.OomStanding() is { } standing) ServerLog.Log(standing);
    // Before anything is written to them: a successor's standard streams are its donor's.
    if (BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeLaunch.IsAdopting(args))
        BeagleTerm.SessionServer.LiveUpgrade.InheritedStartupLog.NarrowStandardStreams();
    ConfigureEmulatorTrace();
    Console.Error.WriteLine($"daemon starting pid={Environment.ProcessId} pshome={AppContext.BaseDirectory}");
    Console.Error.Flush();

    // FIRST, before anything that can spawn a child. The ignored SIGINT/SIGQUIT this daemon
    // inherits from the shell's background-job setup passes through exec into every PTY child
    // (see NativeSignals). Doing this after StartAsync left a window in which an early client
    // could create a PTY whose shell had a dead Ctrl+C for its whole life. It also has to stay
    // ahead of PosixSignalRegistration below: .NET then installs a real handler, and a handler —
    // unlike SIG_IGN — is reset to default across exec, which is what the children want.
    NativeSignals.ClearInheritedSignalIgnores();

    // Also before anything can spawn a child: the remote launch turns the managed debugger
    // transport off for THIS process (its clr-debug-pipe FIFOs outlive every kill), and the runtime
    // has read it by now. A child must not inherit it — the user's own `dotnet` programs in a
    // remote terminal would silently lose their debugger. See DaemonLaunchEnvironment. Likewise the
    // launch's private TMPDIR, where the runtime has put this process's endpoints by now: the user's
    // comes back, and PowerShell's host pipe is kept from the shared temp directory (RuntimeTempAdoption).
    RuntimeTempAdoption.AtStartup(PathSettings.Current);
    DaemonLaunchEnvironment.RemoveFromProcess();
    if (GlobalizationFallback.IsActive)
        ServerLog.Log("no usable ICU on this host: running without language-specific sorting and formatting (invariant globalization)");

    // E2E only (MinimalShells): say once whether this daemon's shells skip profile and rc files.
    MinimalShellPolicy.Announce();

    // E2E only (AgentStandIns): agent CLIs start from the run's stand-ins, never from the box.
    if (AgentStandIns.Current.Enabled)
    {
        ServerLog.Log(AgentStandIns.Current.Describe());
        AgentStandIns.Current.ApplyToProcessPath();
    }

    // The payload's tools arrive without their execute bit (see MakeToolsExecutable); before the
    // first terminal puts them on its PATH.
    PtyEnvironment.MakeToolsExecutable(AppContext.BaseDirectory);

    ConfigurePtyHost();

    // A live upgrade's successor (docs/design/live-upgrade.md): take the terminals BEFORE binding —
    // the donor releases the socket only once we hold them.
    BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeLaunch? handover;
    try { handover = await BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeLaunch.ReceiveIfAskedAsync(args); }
    catch (Exception ex)
    {
        ServerLog.Log($"live-upgrade: adoption failed before binding: {ex.GetType().Name}: {ex.Message}");
        Console.Error.WriteLine($"live upgrade failed: {ex.Message}");
        return 4;
    }

    // The real daemon writes the hub step guard's shims; a test daemon never does (HubGuard/HubStepGuard.ShimRoot).
    BeagleTerm.SessionServer.HubGuard.HubStepGuard.ShimRoot = BeagleTermPaths.DataDirectory;
    // This host's smart cd, as RunLocalAsync has it: without it cd and z on a WSL or SSH host are the plain cd.
    BeagleTerm.SessionServer.SmartCd.SmartCdEngine.StartForDaemon();
    BeagleTerm.SessionServer.PromptTable.StartForDaemon();
    SessionServer server;
    BeagleTerm.Store.StoreRecovery? recovered;
    try
    {
        // One try: whoever deploys and starts this server tries again itself, and shows the cause meanwhile.
        (var desktops, recovered) = await new DesktopStoreStart(DesktopStoreStart.DefaultPath, SocketPathBuilder.Build("session-server"),
            successor: handover is not null, longest: TimeSpan.Zero, say: null).OpenAsync();
        server = new SessionServer(desktops)
        {
            CrashRecovery = true, TakesCrashLeftovers = handover is null, AdoptsFromDonor = handover is not null, RemoteHolders = RemoteHolderLookup(),
        };
    }
    catch (SocketInUseException ex) when (handover is null) { return StartRefused(ex); }
    catch (Exception ex)
    {
        if (handover is not null) await handover.AbortAsync(ex.GetType().Name); // the donor keeps its terminals now, not when it stops waiting
        handover?.Dispose();
        return StartFailed(ex);
    }
    handover?.Expect(server);
    var runspaceHosts = ConfigureRunspaceHosts();
    if (!runspaceHosts && SpareHostPool.CreateForDaemon() is { } spareHosts) server.EnableSpareHosts(spareHosts);
    server.EnableIdleMemoryTrim();
    server.EnableStateSummarizer();
    server.EnableThreadJudge();

    try
    {
        await server.StartAsync();
        if (handover is not null) await handover.CompleteAsync(server);
    }
    catch (Exception ex) when (handover is not null)
    {
        // The socket first: the donor re-binds it on our "fail", and finding it held would read as success.
        await server.AbandonEndpointAsync();
        await handover.AbortAsync(ex.GetType().Name);
        handover.Dispose();
        return 4;
    }
    catch (SocketInUseException ex)
    {
        // A live daemon already owns this socket. Exiting cleanly (and WITHOUT stealing the path)
        // is the whole point: the previous behaviour unlinked the incumbent's socket and bound
        // over it, leaving the first daemon holding every PTY, agent chat and runspace it owned
        // while being unreachable to any new connect. The caller reconnects to the incumbent.
        ServerLog.Log($"daemon start refused: {ex.Message}");
        Console.Error.WriteLine(ex.Message);
        return 3;
    }
    catch (Exception ex)
    {
        return StartFailed(ex);
    }

    Console.Error.WriteLine(
        $"{SocketPathBuilder.DaemonListeningPrefix}{server.SocketPath} (pid {Environment.ProcessId})");

    // Same prewarm the local daemon does (see RunLocalAsync): the one-time PowerShell SDK cost
    // is paid here, overlapped with the GUI's bridge bring-up, rather than on the user's first
    // WSL/SSH session. This path used to skip it, so every remote daemon's first sm.connect was
    // the cold ~6.5s one.
    WarmPowerShellInBackground(runspaceHosts);

    // Housekeeping for the host: the runtime endpoints killed .NET processes left in the temp
    // directory (ours above all — daemons here are killed routinely). Once, after a delay that
    // clears the prewarm, at Lowest priority. Linux only. See RuntimeTempSweeper.
    RuntimeTempSweeper.ScheduleAfterStartup();
    // And the install directories other named instances left on this host and stopped using
    // (never the default's, never one with a live daemon). See InstanceDirSweeper.
    InstanceDirSweeper.ScheduleAfterStartup();
    // Leftover processes its terminals' agents leave behind (a Monitor's `tail -F` whose agent ended): noticed every
    // minute from the shared process table, the provable ones ended. Linux only. See Leftovers/LeftoverWatch.
    server.StartLeftoverWatch();
    // The add-ons this host's addons.kdl declares (docs/features/addons.md): after a live upgrade's terminals are taken,
    // so one still running is taken back rather than started a second time.
    server.StartAddons();
    server.SayWhenTerminalsWontSurvive();
    server.SayWhichChoicesMayBeLost();
    server.ReportReplacedDesktops(recovered);
    server.KeepDesktopCopies(DesktopStoreStart.DefaultPath);

    using var shutdownCts = new CancellationTokenSource();

    // The only graceful stop available to a caller that is not this process's parent shell.
    // SaveState is already done by the handler before this runs; ending the loop takes us
    // through DisposeAsync, which is what releases sockets, PTYs and runspaces in order.
    server.EnableRemoteShutdown(reason =>
    {
        Console.Error.WriteLine($"Received server.shutdown ({reason}), stopping...");
        shutdownCts.Cancel();
    });
    _ = KeepEndpointAsync(server, publishDiscovery: false, shutdownCts.Token);

    PosixSignalRegistration? sigterm = null;
    PosixSignalRegistration? sigint = null;

    try
    {
        sigterm = OnStopSignal(PosixSignal.SIGTERM, () =>
        {
            Console.Error.WriteLine("Received SIGTERM, saving state...");
            // In the daemon's own log, with what memory looked like: a SIGTERM names no sender, and
            // the next boot line otherwise follows the last request with nothing to say why.
            ServerLog.Log($"received SIGTERM (not a server.shutdown request); {ProcessTitle.MemoryAtSignal() ?? ""}");
            // The ledger first: the sender may not wait for dispose (RecordAndSaveOnSignal).
            server.RecordAndSaveOnSignal();
            shutdownCts.Cancel();
        });
        sigint = OnStopSignal(PosixSignal.SIGINT, () =>
        {
            Console.Error.WriteLine("Received SIGINT, saving state...");
            server.RecordAndSaveOnSignal();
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

    await DisposeDaemonAsync(server);
    handover?.Dispose();

    sigterm?.Dispose();
    sigint?.Dispose();

    Console.Error.WriteLine("Session server stopped.");
    return 0;
}

// The daemon looks after its endpoint (SessionServer.CheckEndpointAsync): a socket file that has gone (its directory
// cleaned under it) is bound again, so it stays the one every client reaches and no second daemon is started beside it;
// and a path another daemon answers on is no longer its to claim. Then, in local mode, it keeps the discovery entry
// naming it.
//
// The daemon serving the local socket keeps the discovery entry naming it. The entry is how a window, the installer's
// --stop-local and --upgrade-daemon find the daemon, and it can stop naming it while the daemon runs: a write that failed
// (on Windows a rename over a file someone is reading fails), a donor's entry a live upgrade left behind, a file removed
// by hand. Checked every few seconds and rewritten only when it names anything else; stops for good once this daemon no
// longer serves the socket (handed over, stopping).
static async Task KeepEndpointAsync(BeagleTerm.SessionServer.SessionServer server, bool publishDiscovery, CancellationToken ct)
{
    var reported = false;
    try
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            if (server.HandedOver) return;
            // A displaced one is still looked at: it ends with the last of its terminals.
            await server.CheckEndpointAsync(verify: server.SomeoneElseClaimsEndpoint(), ct);
            if (!publishDiscovery) continue;
            // Between releasing the socket to a successor and knowing it serves (or taking it back), nobody's entry.
            if (!server.ServesLocalSocket) continue;
            try
            {
                if (BeagleTerm.Utilities.LocalServerDiscovery.EnsurePublished(server.LocalSocketPath) is { } replaced)
                    ServerLog.Log(replaced < 0
                        ? "discovery: there was no entry for this daemon; published it"
                        : $"discovery: the entry named pid {replaced}, not this daemon; published this one");
                reported = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!reported) ServerLog.Log($"discovery: could not publish this daemon ({ex.GetType().Name}: {ex.Message}); still trying");
                reported = true;
            }
        }
    }
    catch (OperationCanceledException) { }
}

// A signal that asks the daemon to stop. Marked as handled, or .NET ends the process as soon as the handler returns, while
// the teardown has only begun: its terminals then lost their PTY under them instead of being hung up first (PowerShell
// aborts when that meets its key reader), and its socket stayed behind. A teardown that hangs is the sender's to kill.
static PosixSignalRegistration OnStopSignal(PosixSignal signal, Action stop) =>
    PosixSignalRegistration.Create(signal, context => { context.Cancel = true; stop(); });

// A daemon that handed its terminals to a successor must end: still running, it is parent of every shell, holds
// every master and its fleet holds, and a host showed four of five such donors still alive hours later. Its
// teardown is bounded, then the process ends anyway (every thread the daemon starts is a background thread): the
// successor holds its own copy of every master, so this exit hangs nothing up, and nothing of the terminals is
// this daemon's to save.
static async Task DisposeDaemonAsync(BeagleTerm.SessionServer.SessionServer server)
{
    if (!server.HandedOver)
    {
        await server.DisposeAsync();
        return;
    }
    try { await server.DisposeAsync().AsTask().WaitAsync(BeagleTerm.SessionServer.SessionServer.HandedOverDisposeBound); }
    catch (TimeoutException)
    {
        Console.Error.WriteLine("Handed over: teardown did not finish in time; exiting anyway.");
        BeagleTerm.SessionServer.ServerLog.Log("live-upgrade: the handed-over daemon's teardown overran its bound; exiting anyway");
    }
}

static async Task<int> RunLocalAsync(string[] args)
{
    ConfigurePowerShellSdk();
    // Before anything reads the temp directory or starts a child: the socket directory is named after the user's
    // TMPDIR where there is no XDG_RUNTIME_DIR, and the terminals inherit it. See RunDaemonAsync.
    RuntimeTempAdoption.AtStartup(PathSettings.Current);
    LaunchDirectory.EnterDaemonDirectory(); // as RunDaemonAsync
    BeagleTerm.Core.Utilities.CoreLog.Sink = (category, message) => ServerLog.Log(message, category); // as RunDaemonAsync
    ProcessTitle.Set(ProcessTitle.Daemon); // before the first await, on the main thread: see RunDaemonAsync
    if (ProcessTitle.OomStanding() is { } standing) ServerLog.Log(standing);
    ConfigureEmulatorTrace();
    SessionServer.LaunchArgs = args;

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

    // Before the accept loop is live, so no PTY child can be spawned under an inherited SIG_IGN;
    // before PosixSignalRegistration, so .NET installs a real handler over SIG_DFL. See
    // RunDaemonAsync and NativeSignals for why both orderings are load-bearing.
    NativeSignals.ClearInheritedSignalIgnores();
    MinimalShellPolicy.Announce(); // E2E only: see RunDaemonAsync

    // A nonzero port is an isolated test daemon: its terminals are its own, never a shared host's.
    if (port == 0) ConfigurePtyHost();

    BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeLaunch? handover;
    try { handover = await BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeLaunch.ReceiveIfAskedAsync(args); }
    catch (Exception ex)
    {
        ServerLog.Log($"live-upgrade: adoption failed before binding: {ex.GetType().Name}: {ex.Message}");
        Console.Error.WriteLine($"live upgrade failed: {ex.Message}");
        return 4;
    }

    // The real daemon writes the hub step guard's shims; a test daemon (a nonzero seed) never does.
    if (port == 0) BeagleTerm.SessionServer.HubGuard.HubStepGuard.ShimRoot = BeagleTermPaths.DataDirectory;
    // The smart cd's record and zoxide link: a real daemon's only, so no test writes the user's history.
    if (port == 0) BeagleTerm.SessionServer.SmartCd.SmartCdEngine.StartForDaemon();
    if (port == 0) BeagleTerm.SessionServer.PromptTable.StartForDaemon();
    SessionServer server;
    BeagleTerm.Store.StoreRecovery? recovered = null;
    try
    {
        BeagleTerm.Store.SessionStore? desktops = null;
        // The window reads the first lines of this output: a problem with the file is said there, and it is waited out.
        if (port == 0)
            (desktops, recovered) = await new DesktopStoreStart(DesktopStoreStart.DefaultPath, SocketPathBuilder.Build("local-server"),
                successor: handover is not null, longest: handover is null ? DesktopStoreStart.LongestLocal : TimeSpan.Zero,
                say: message => Console.WriteLine(BeagleTerm.Store.StoreProblemLine.Write(message))).OpenAsync();
        server = new SessionServer(port, desktops)
        {
            CrashRecovery = port == 0, TakesCrashLeftovers = port == 0 && handover is null, AdoptsFromDonor = handover is not null,
            RemoteHolders = port == 0 ? RemoteHolderLookup() : null,
        };
    }
    catch (SocketInUseException ex) when (handover is null) { return StartRefused(ex); }
    catch (Exception ex)
    {
        if (handover is not null) await handover.AbortAsync(ex.GetType().Name); // as RunDaemonAsync
        handover?.Dispose();
        return StartFailed(ex);
    }
    handover?.Expect(server);
    // Production only: a nonzero seed is an isolated test daemon (see SessionServer(int)), which
    // should not hold a runspace nobody asked for.
    var runspaceHosts = port == 0 && ConfigureRunspaceHosts();
    if (port == 0 && !runspaceHosts && SpareHostPool.CreateForDaemon() is { } spareHosts) server.EnableSpareHosts(spareHosts);
    if (port == 0) server.EnableIdleMemoryTrim();
    if (port == 0) server.EnableStateSummarizer();
    if (port == 0) server.EnableThreadJudge();
    try
    {
        if (SlowStartForTests.Start is { } slow && slow > TimeSpan.Zero) await Task.Delay(slow);
        await server.StartLocalAsync();
        if (handover is not null) await handover.CompleteAsync(server);
    }
    catch (Exception ex) when (handover is not null)
    {
        // The socket first: the donor re-binds it on our "fail", and finding it held would read as success.
        await server.AbandonEndpointAsync();
        await handover.AbortAsync(ex.GetType().Name);
        handover.Dispose();
        return 4;
    }
    catch (SocketInUseException ex)
    {
        // See RunDaemonAsync: refuse rather than steal the incumbent's socket. Exit code 3 is
        // distinct from a generic failure so the spawning GUI can retry discovery + connect
        // instead of reporting a broken daemon.
        ServerLog.Log($"local daemon start refused: {ex.Message}");
        Console.Error.WriteLine(ex.Message);
        return 3;
    }
    catch (Exception ex)
    {
        return StartFailed(ex);
    }

    // Record socket path+pid to the well-known discovery file so a restarted GUI can RECONNECT to
    // this surviving daemon (tmux contract) instead of spawning a fresh one. Best-effort.
    //
    // BEFORE the stdout announcement below, and therefore before the prewarm. That line is this
    // daemon's public "I am serving on this path", and every consumer treats it as such — so
    // anything a consumer will need must already be published when it goes out. Written after it,
    // this daemon was bound, accepting and PASSING HEALTH CHECKS while still invisible to
    // discovery: measured at 11.1s on a cold first daemon, because Write resolves the process
    // start time (a cold Process.GetProcessById, enumerating the process table) on a machine the
    // prewarm has just put under an assembly-load storm. Anything reconnecting inside that window
    // — a second GUI, a reattach after Dispose, the spawn-race retry — found no entry and reported
    // "another local SessionServer holds the socket, but it could not be discovered or reached"
    // against a daemon that was alive and healthy. Publish, then announce.
    //
    // A failure is LOGGED, not only printed: a live upgrade's successor has no reader on stderr (the donor started it,
    // and the window that read the donor's is gone), and an entry that does not name the daemon serving the socket is
    // what started a daemon every ~13s against a live one after an upgrade. The keeper below repairs it.
    try { BeagleTerm.Utilities.LocalServerDiscovery.Write(server.LocalSocketPath); }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to write local discovery file: {ex.Message}");
        ServerLog.Log($"discovery: could not publish this daemon ({ex.GetType().Name}: {ex.Message}); retrying in the background");
    }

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
    WarmPowerShellInBackground(runspaceHosts);

    // The endpoints killed processes of this app left in the private runtime temp directory (Linux only).
    RuntimeTempSweeper.ScheduleAfterStartup();
    // A local daemon on Linux is as good a caretaker of this home's stale named-instance
    // directories as a remote one (Linux only; returns at once elsewhere).
    InstanceDirSweeper.ScheduleAfterStartup();
    // And of the leftover processes its terminals' agents leave (Linux only). See Leftovers/LeftoverWatch.
    server.StartLeftoverWatch();
    // The add-ons this host's addons.kdl declares (docs/features/addons.md): after a live upgrade's terminals are taken,
    // so one still running is taken back rather than started a second time.
    server.StartAddons();
    server.SayWhenTerminalsWontSurvive();
    server.SayWhichChoicesMayBeLost();
    if (port == 0)
    {
        server.ReportReplacedDesktops(recovered);
        server.KeepDesktopCopies(DesktopStoreStart.DefaultPath);
        server.ReportDataFolderPlace(DesktopStoreStart.DefaultPath);
    }

    Console.Error.WriteLine(
        $"beagle-session-server (local) listening on {server.LocalSocketPath} (pid {Environment.ProcessId})");

    using var shutdownCts = new CancellationTokenSource();

    // `--stop-local` reaches a LOCAL daemon only through this. There is no SIGTERM on Windows,
    // where this mode mostly runs, so before the RPC existed the only stop was Process.Kill —
    // which runs neither SaveState nor the discovery/socket cleanup below, and tells the GUI
    // still attached nothing at all. See SessionServer.EnableRemoteShutdown.
    server.EnableRemoteShutdown(reason =>
    {
        Console.Error.WriteLine($"Received server.shutdown ({reason}), stopping...");
        shutdownCts.Cancel();
    });

    PosixSignalRegistration? sigterm = null;
    PosixSignalRegistration? sigint = null;

    try
    {
        sigterm = OnStopSignal(PosixSignal.SIGTERM, () =>
        {
            ServerLog.Log($"received SIGTERM (not a server.shutdown request); {ProcessTitle.MemoryAtSignal() ?? ""}");
            server.RecordAndSaveOnSignal();
            shutdownCts.Cancel();
        });
        sigint = OnStopSignal(PosixSignal.SIGINT, () =>
        {
            server.RecordAndSaveOnSignal();
            shutdownCts.Cancel();
        });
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

    _ = KeepEndpointAsync(server, publishDiscovery: true, shutdownCts.Token);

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
    // Not after a live upgrade: the entry is the successor's now. Nor when another daemon serves the path: the entry names it,
    // before this one has noticed (SomeoneElseClaimsEndpoint), or will in a moment (displaced).
    if (!server.HandedOver && !server.Displaced && !server.SomeoneElseClaimsEndpoint()) BeagleTerm.Utilities.LocalServerDiscovery.Clear();
    await DisposeDaemonAsync(server);
    handover?.Dispose();

    sigterm?.Dispose();
    sigint?.Dispose();

    Console.Error.WriteLine("Session server stopped.");
    return 0;
}

static int RunStopLocal(string[] args)
{
    // Scoped to THIS instance's runtime namespace unless --all-instances is asked for.
    //
    // Crossing the boundary is a real need — the namespace is {TEMP}/beagle-term-{UID|UserName},
    // an isolated E2E backend sets UID to separate itself, and a namespace-local stop printed
    // "No running local session daemon" while a stale daemon was still serving pre-rebuild code,
    // which reads as "nothing to clean up" at exactly the wrong moment. But it is also a reach
    // ACROSS instance isolation: as the default it meant a stop issued for an E2E run tore down
    // the developer's own daemon and every terminal in it, in another namespace, with no mention
    // of having done so. So it is a flag, and the daemons that were stopped are named on stdout.
    var allInstances = Array.IndexOf(args, "--all-instances") >= 0;

    // --only-pids 12,34 narrows the stop to daemons with those recorded pids (the installer's
    // verified set); a malformed list stops nothing rather than widening to everything.
    HashSet<int>? onlyPids = null;
    var onlyIndex = Array.IndexOf(args, "--only-pids");
    if (onlyIndex >= 0)
    {
        onlyPids = [];
        if (onlyIndex + 1 < args.Length)
            foreach (var part in args[onlyIndex + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, out var pid)) { onlyPids.Clear(); break; }
                onlyPids.Add(pid);
            }
    }

    // Anything the stop declines to do (a pid that turned out to belong to some other process by
    // the time the kill would have run) is said on stderr rather than swallowed — otherwise the
    // absence of a "stopped" line reads as "there was nothing there".
    // The daemon warns its terminals before it stops (a plan with a deadline); --immediately is the force behaviour.
    var immediately = Array.IndexOf(args, "--immediately") >= 0;
    TimeSpan? grace = null;
    var graceIndex = Array.IndexOf(args, "--grace");
    if (graceIndex >= 0 && graceIndex + 1 < args.Length && int.TryParse(args[graceIndex + 1], out var graceSeconds) && graceSeconds >= 0)
        grace = TimeSpan.FromSeconds(graceSeconds);

    // --live-first: each daemon is first asked to hand its terminals to THIS build (a live upgrade,
    // docs/design/live-upgrade.md) instead of stopping. One that does (Linux; Windows through the PTY host) keeps every terminal
    // running and is not stopped; one that refuses (an older build, a platform without a handover yet)
    // is stopped as before — gracefully, its cut-off work recorded in the shutdown ledger.
    var upgraded = new List<string>();
    // The daemons asked for that nothing sent to their socket reaches (another daemon serves it): reported, and the exit
    // code says so, because "upgraded" printed for the namespace would otherwise read as "they were".
    var unreachable = new List<BeagleTerm.Utilities.LocalServerDiscovery.Discovered>();
    var asked = onlyPids is null ? null : new HashSet<int>(onlyPids);
    foreach (var found in BeagleTerm.Utilities.LocalServerDiscovery.FindAll(allInstances))
        if (found.Unreachable is { } lost && (asked is null || asked.Contains(lost.Pid))) unreachable.Add(found);
    if (Array.IndexOf(args, "--live-first") >= 0)
    {
        var remaining = new HashSet<int>();
        foreach (var found in BeagleTerm.Utilities.LocalServerDiscovery.FindAll(allInstances))
        {
            // found.Endpoint is the daemon that ANSWERS on the socket, which is the one the upgrade reaches and the one named.
            if (onlyPids is not null && !onlyPids.Contains(found.Endpoint.Pid)) continue;
            var (code, line) = BeagleTerm.SessionServer.LiveUpgrade.LiveUpgradeClient
                .UpgradeAtAsync(found.Endpoint.SocketPath, key: null, command: null).GetAwaiter().GetResult();
            if (code == 0) upgraded.Add($"Local session daemon upgraded live: {found.Namespace} (pid {found.Endpoint.Pid}): {line}");
            else
            {
                Console.Error.WriteLine($"live upgrade of pid {found.Endpoint.Pid} did not happen ({line}); stopping it instead");
                remaining.Add(found.Endpoint.Pid);
            }
        }
        onlyPids = remaining;
    }

    var stopped = BeagleTerm.Utilities.LocalServerDiscovery.StopAll(
        allInstances, reason: "--stop-local", log: Console.Error.WriteLine, onlyPids: onlyPids,
        immediately: immediately, grace: grace);
    foreach (var line in upgraded) Console.WriteLine(line);
    foreach (var u in unreachable)
    {
        // Machine-readable for the installer, then said for a person.
        Console.WriteLine($"BEAGLE_UNREACHABLE pid={u.Unreachable!.Pid} servedBy={u.Endpoint.Pid}");
        Console.Error.WriteLine($"Session daemon pid {u.Unreachable.Pid} ({u.Namespace}) no longer serves its socket: pid {u.Endpoint.Pid} " +
            "answers on it. It was neither upgraded nor stopped — nothing sent to the socket reaches it — and it may still run " +
            "terminals. Retire it by stopping that process; where terminals live in the PTY host (Windows), the serving daemon " +
            "takes them over once it has gone.");
    }
    // 5: a daemon asked for could not be reached at all. Whatever else happened is printed above.
    if (unreachable.Count > 0) return 5;
    if (stopped.Count == 0 && upgraded.Count > 0) return 0;

    if (stopped.Count == 0)
    {
        Console.WriteLine(allInstances
            ? "No running local session daemon (checked all runtime namespaces)."
            : "No running local session daemon in this instance's runtime namespace " +
              "(use --all-instances to check every namespace on this machine).");
        return 0;
    }

    foreach (var s in stopped)
    {
        Console.WriteLine($"Local session daemon stopped: {s.Namespace} (pid {s.Pid}, " +
            $"{(s.Graceful ? "graceful" : "killed — it did not answer server.shutdown")})");
    }

    return 0;
}

static async Task<int> RunAttachAsync()
{
    ProcessTitle.Set(ProcessTitle.Attach); // before the first await, on the main thread: see RunDaemonAsync
    // Where the daemon IS, not where one starting now would be: the XDG runtime dir can appear after
    // the daemon chose the temp directory (WSLg, on a freshly booted distro).
    var socketPath = BeagleTerm.Utilities.SocketPathBuilder.ForClient("session-server");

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

static async Task<int> RunTcpRelayAsync(string[] args)
{
    using var cts = new CancellationTokenSource();
    using var sigterm = TryRegister(PosixSignal.SIGTERM, cts);
    using var sighup = TryRegister(PosixSignal.SIGHUP, cts);
    return await TcpStdioRelay.RunAsync(args, cts.Token);

    static PosixSignalRegistration? TryRegister(PosixSignal signal, CancellationTokenSource cts)
    {
        try { return PosixSignalRegistration.Create(signal, _ => cts.Cancel()); }
        catch (PlatformNotSupportedException) { return null; }
    }
}

static async Task<int> RunScriptAsync(string[] args)
{
    ConfigurePowerShellSdk();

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
/// Builds a complete throwaway <see cref="PowerShellHost"/> on a background thread so the costs
/// that are one-time-per-process are already paid when the first session arrives.
///
/// <para>
/// A full host, not a bare runspace open. Measured breakdown of a cold session construction
/// (~6.5s): <c>runspaceOpen=32ms</c> but <c>psbashModule=4263ms</c>, <c>inject=1050ms</c>,
/// <c>setLocation=610ms</c>, <c>psbashrc=498ms</c>. The earlier bare-runspace prewarm warmed the
/// 32ms and left the other 6.4s cold, which is why it measured as no improvement at all. Warming
/// has to run the same code path a session runs.
/// </para>
/// <para>
/// The host is disposed once it has also warmed completion — it is a warmer, not the spare. It is
/// built without a session's job-manager binding, injected PATH and default <c>.psbashrc</c>, so it
/// cannot be handed to one; what carries over is process-level (assembly load, JIT, PS module
/// analysis caches). The host a session CAN adopt is built afterwards, with that session's exact
/// parameters, by <see cref="SpareHostPool{TSpare}"/>.
/// </para>
/// <para>
/// Lowest thread priority so it never competes with an early real request, and every failure is
/// swallowed: this is an optimisation, and a daemon that cannot warm must still serve. A session
/// that has to WAIT for it is not competing with it, so the gate raises it to the waiter's priority
/// for the rest of its build (<see cref="HostConstructionGate"/>) — otherwise the first connect
/// waited on a Lowest-priority build (measured: 6.2s, the prewarm itself 8.7s, 21.7s under load).
/// </para>
/// </summary>
/// <summary>
/// Turns runspace hosts on for this daemon when <c>BEAGLE_PS_HOST</c> asks (docs/design/live-upgrade.md §11).
/// The in-daemon spare pool is then not built: a session's runspace is in its own process.
/// </summary>
static bool ConfigureRunspaceHosts()
{
    var options = BeagleTerm.SessionServer.RunspaceHost.RunspaceHostLauncher.FromEnvironment(defaultOn: false);
    BeagleTerm.SessionServer.RunspaceHost.RunspaceHostLauncher.Configure(
        options is null ? null : new BeagleTerm.SessionServer.RunspaceHost.RunspaceHostLauncher(options));
    return options is not null;
}

static void WarmPowerShellInBackground(bool runspaceHosts = false)
{
    // Whether a run under way at a live upgrade keeps its result here: tried once, now, while nothing waits for it.
    _ = BeagleTerm.SessionServer.LiveUpgrade.ExitTrial.Answer;

    // The user's shell environment first, and alone. Every child this daemon starts is built from
    // the process environment, so the rc files' PATH has to be in it: applied here once, for the
    // daemon's life (UserShellEnvironment). It is asked BEFORE the prewarm, not beside it: on a
    // cold WSL daemon the two together stretched the shell's answer past its old 5s deadline, the
    // failure was cached, and every session on that daemon ran with the bare
    // `wsl.exe -e sh -c` PATH — `env claude` not found, the distro's node instead of the user's.
    UserShellEnvironment.ApplyToProcessWhenReady(m => ServerLog.Log(m, "shell-env"));
    // Windows: new terminals get the registry's environment where it moved on from the daemon's
    // (an install that added to PATH after it started), laid over each child, never written into
    // the process (WindowsEnvironmentRefresh, EnvironmentRefresh). A no-op elsewhere.
    WindowsEnvironmentRefresh.Start(m => ServerLog.Log(m, "env-refresh"));
    var shellEnvironment = UserShellEnvironment.StartProbe(m => ServerLog.Log(m, "shell-env"));

    var thread = new Thread(() =>
    {
        try
        {
            // Bounded: a shell that never answers must not leave the daemon cold for good. The
            // probe keeps running past this and applies its answer whenever it lands.
            shellEnvironment.Wait(TimeSpan.FromSeconds(15));

            BeagleTerm.SessionServer.RunspaceHost.RunspaceHostLauncher.PruneFormerCopies();
            if (runspaceHosts && BeagleTerm.SessionServer.RunspaceHost.RunspaceHostLauncher.Current is { } launcher)
            {
                // Sessions run in host processes: what is worth paying ahead here is the copy they
                // start from, not a runspace in this process that no session will use.
                var copy = launcher.EnsureInstalled();
                BeagleTerm.SessionServer.RunspaceHost.RunspaceHostLauncher.PruneCopies(launcher.Settings, keep: copy);
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using (var jobs = new BeagleJobManager(LaunchDirectory.ForChildren))
            using (var host = PowerShellWarmup.Serialize("prewarm", () =>
                new PowerShellHost("prewarm", jobs,
                    converters: BeagleServices.Converters,
                    services: BeagleServices.Registrations)))
            {
                ServerLog.Log($"PowerShell prewarm completed in {sw.ElapsedMilliseconds}ms", "prewarm");

                // Then the first Tab's cost, which is also process-wide: the first command-name
                // completion analyses every module on the path, and on a cold daemon it overran the
                // completion engine's 2s budget, so the user's first Tab came back with no native
                // completions (measured: 3374ms, none). Paid here instead (~2.8s), after which a
                // session host's first Get-Proc answers in ~65ms (SpareHostProbe).
                //
                // OUTSIDE the construction gate, deliberately: inside it, the first sm.connect would
                // wait for this too, trading the first prompt for the first Tab. At Lowest priority
                // and with nothing waiting on it, it only soaks up CPU the session build leaves idle
                // (SpareHostProbe.SessionBuild_DuringCompletionWarmup measures the overlap).
                sw.Restart();
                var warmed = host.WarmCompletions(PowerShellWarmup.MaxWait);
                ServerLog.Log($"completion warm-up completed in {sw.ElapsedMilliseconds}ms ({warmed})", "prewarm");
            }

            // The throwaway host is disposed: everything it and the completion warm-up allocated
            // is garbage now, and it is the largest burst this daemon ever produces. Compact it and
            // hand the pages back rather than idle on them (MemoryTrim) — off this thread, which is
            // Lowest priority and must not hold a blocking collection hostage.
            MemoryTrim.Schedule("prewarm done");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"PowerShell prewarm skipped: {ex.GetType().Name}: {ex.Message}", "prewarm");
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
    PsHost,
    RemoteHost,
    WritePsBash,
    Upgrade,
    Paths,
    TcpRelay,
    Daemon,
    Local,
    StopLocal,
    Attach,
    Run,
    Version,
    HashDir,
    ListDir,
    Help
}
