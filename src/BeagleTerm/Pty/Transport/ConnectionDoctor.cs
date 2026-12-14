using System.Runtime.InteropServices;
using BeagleTerm.App;
using BeagleTerm.Utilities;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Status of a single diagnostic check.
/// </summary>
public enum DiagnosticStatus { Ok, Warning, Error }

/// <summary>
/// Result of a single diagnostic check. Fix is non-null when the issue is auto-fixable;
/// FixAction identifies which fix the frontend can trigger (e.g. "redeploy", "restart-daemon").
/// </summary>
public sealed record DiagnosticResult(
    string Stage,
    DiagnosticStatus Status,
    string Message,
    string? Fix = null,
    string? FixAction = null)
{
    /// <summary>A command for the user to run on the host, shown with Copy.</summary>
    public string? Command { get; init; }

    /// <summary>The terminal "Install it for me" opens (<see cref="HostSetupProblem.Terminal"/>).</summary>
    public IReadOnlyList<string>? Terminal { get; init; }
}

/// <summary>
/// Runs structured diagnostic checks against SSH/workspace and WSL connections.
/// Each check produces a <see cref="DiagnosticResult"/> streamed to the caller via
/// <see cref="IProgress{DiagnosticResult}"/>. The service is stateless; create one
/// per doctor invocation.
///
/// <para>
/// The doctor must predict what a connect will do, so it asks the connect path's own questions
/// rather than keeping its own: the socket layout, the stale-socket rule and the dotnet probe are
/// <see cref="RemoteConnectionBase"/>'s, and SSH commands go through the same login-shell wrap.
/// It carried a private copy of each and all four had drifted — most seriously, it called a
/// socket with no pid file STALE and offered to delete it, the exact removal the connect path
/// stopped doing because it orphaned live daemons.
/// </para>
/// <para>
/// A transport differs in two things only: how the host is reached before a bridge exists
/// (<see cref="OpenShellAsync"/>) and which preflight stages that needs. Every stage after that
/// — deploy, daemon, bridge, and every fix — is written once over a <see cref="HostShell"/> and
/// the config's own <see cref="ISessionBridgeManager"/>.
/// </para>
/// </summary>
internal sealed class ConnectionDoctor
{
    // This instance's install directory, as the connect path names it — the doctor kept a private
    // ".beagle-term", so under any named instance it inspected a directory the connect never used.
    private static string RemoteServerDir => RemoteConnectionBase.RemoteServerDirName;
    private const string RemoteServerBinary = "workspace-server";

    private static readonly TimeSpan SshConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Runs a POSIX <c>sh</c> script on the host and returns its stdout; throws on a nonzero exit.</summary>
    private delegate Task<string> HostShell(string script, CancellationToken ct);

    private readonly Func<TransportConfig, ISessionBridgeManager?> _managerFor;

    /// <param name="managerFor">
    /// The bridge manager that serves a config (<c>ITransportResolver.GetBridgeManager</c>). The
    /// doctor's bridge check reads the connection it holds (never opening one), and its reconnect
    /// fixes go through it, so they exercise the same connection a session would use.
    /// </param>
    public ConnectionDoctor(Func<TransportConfig, ISessionBridgeManager?> managerFor)
    {
        _managerFor = managerFor;
    }

    /// <summary>
    /// Single socket/PID probe. Emits <c>RUNNING:&lt;pid&gt;</c>, <c>STALE</c> (socket present, pid
    /// known and provably dead), <c>UNVERIFIED</c> (socket present, no pid file — the absence of
    /// evidence, not evidence of a crash) or <c>STOPPED</c>.
    /// </summary>
    internal static string DaemonStatusScript =>
        RemoteConnectionBase.RemoteSocketPathPrologue + "; " +
        "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
        "if [ ! -S \"$SOCK\" ]; then echo STOPPED; " +
        "elif [ -z \"$_PID\" ]; then echo UNVERIFIED; " +
        "elif kill -0 \"$_PID\" 2>/dev/null; then echo \"RUNNING:$_PID\"; " +
        "else echo STALE; fi";

    /// <summary>
    /// The clean-socket fix: the connect path's own corpse cleanup, then the leftovers of a socket
    /// that is gone. It cannot remove a live daemon's socket whatever the caller believed when it
    /// asked — it prints <c>KEPT</c> instead.
    /// </summary>
    internal static string CleanSocketScript =>
        RemoteConnectionBase.RemoteSocketPathPrologue + "; " +
        RemoteConnectionBase.RemoteStaleSocketCleanupScript + "; " +
        "if [ -S \"$SOCK\" ]; then echo KEPT; " +
        "else rm -f \"${SOCK%.sock}.pid\" \"${SOCK%.sock}.sock.key\"; echo CLEANED; fi";

    /// <summary>
    /// Maps <see cref="DaemonStatusScript"/> output to the "daemon" diagnostic.
    /// The Stage/Message/Fix/FixAction strings are the doctor's product — keep them verbatim.
    /// </summary>
    internal static DiagnosticResult InterpretDaemonStatus(string daemonCheck)
    {
        if (daemonCheck.StartsWith("RUNNING:"))
        {
            var pid = daemonCheck["RUNNING:".Length..];
            return new DiagnosticResult("daemon", DiagnosticStatus.Ok,
                $"Daemon running (PID {pid})");
        }

        if (daemonCheck == "STALE")
        {
            return new DiagnosticResult("daemon", DiagnosticStatus.Warning,
                "Stale socket found (daemon crashed); socket needs cleanup",
                "Clean stale socket and restart daemon",
                "clean-socket");
        }

        if (daemonCheck == "UNVERIFIED")
        {
            // No clean-socket offer: a live daemon whose pid file was lost looks exactly like
            // this, and removing its socket leaves it running with no way to reach it.
            return new DiagnosticResult("daemon", DiagnosticStatus.Warning,
                "Daemon socket present but its pid file is missing; cannot tell whether a daemon owns it",
                "Reconnect (a live daemon will answer; nothing is removed)",
                "restart-daemon");
        }

        return new DiagnosticResult("daemon", DiagnosticStatus.Warning,
            "Daemon not running",
            "Start daemon (will happen automatically on next connect)",
            "restart-daemon");
    }

    /// <summary>
    /// Run all diagnostic checks for a connection. Results are reported incrementally via
    /// <paramref name="progress"/>; the complete list is returned when done. A transport with no
    /// session server has nothing to diagnose and yields an empty list.
    /// </summary>
    public Task<List<DiagnosticResult>> DiagnoseAsync(
        TransportConfig config,
        IProgress<DiagnosticResult> progress,
        CancellationToken ct = default)
        => config switch
        {
            WorkspaceTransportConfig workspace => DiagnoseWorkspaceAsync(workspace, progress, ct),
            WslTransportConfig wsl => DiagnoseWslAsync(wsl, progress, ct),
            PsRemoteTransportConfig remoting => DiagnosePsRemoteAsync(remoting, progress, ct),
            _ => Task.FromResult(new List<DiagnosticResult>()),
        };

    private async Task<List<DiagnosticResult>> DiagnoseWorkspaceAsync(
        WorkspaceTransportConfig config,
        IProgress<DiagnosticResult> progress,
        CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();

        void Report(DiagnosticResult r) { results.Add(r); progress.Report(r); }

        // 1. SSH connectivity
        SshClient client;
        try
        {
            client = await ConnectSshAsync(config, ct);
            Report(new DiagnosticResult("ssh", DiagnosticStatus.Ok,
                // The destination the client was given, not Hostname:Port — a port left to
                // ~/.ssh/config is not known here, and naming the parse-time one would claim a
                // port the connect may not have used.
                $"Connected to {SshDestinationBuilder.Build(config)}"));
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("ssh", DiagnosticStatus.Error,
                $"SSH connection failed: {ex.Message}"));
            return results;
        }

        using (client)
        {
            HostShell shell = (script, token) => RunSshAsync(client, script, token);

            // 2. Architecture
            string remoteRid;
            try
            {
                var arch = (await shell("uname -m", ct)).Trim();
                remoteRid = WorkspaceConnection.MapArchToRid(arch);
                Report(new DiagnosticResult("arch", DiagnosticStatus.Ok,
                    $"Architecture: {arch} ({remoteRid})"));
            }
            catch (PlatformNotSupportedException ex)
            {
                Report(new DiagnosticResult("arch", DiagnosticStatus.Error, ex.Message));
                return results;
            }
            catch (Exception ex)
            {
                Report(new DiagnosticResult("arch", DiagnosticStatus.Error,
                    $"Failed to detect architecture: {ex.Message}"));
                return results;
            }

            // 3. .NET runtime
            // "MISSING" is what the probe itself echoes when dotnet is absent, so a failed check
            // falls through to the same (self-contained) selection as a host without dotnet.
            var dotnetVersion = "MISSING";
            try
            {
                dotnetVersion = await ProbeDotnetVersionAsync(shell, ct);
                if (ServerDeployment.IsDotNetCompatible(dotnetVersion))
                {
                    Report(new DiagnosticResult("dotnet", DiagnosticStatus.Ok,
                        $".NET runtime: {dotnetVersion} (framework-dependent deploy possible)"));
                }
                else if (dotnetVersion == "MISSING")
                {
                    Report(new DiagnosticResult("dotnet", DiagnosticStatus.Warning,
                        ".NET runtime not found; will use self-contained build",
                        "Install .NET 10+ for smaller deploys: https://dot.net/install",
                        "install-dotnet"));
                }
                else
                {
                    Report(new DiagnosticResult("dotnet", DiagnosticStatus.Warning,
                        $".NET {dotnetVersion} found but < 10.0; will use self-contained build",
                        "Upgrade to .NET 10+ for smaller deploys",
                        "install-dotnet"));
                }
            }
            catch (Exception ex)
            {
                Report(new DiagnosticResult("dotnet", DiagnosticStatus.Warning,
                    $"Could not check .NET runtime: {ex.Message}"));
            }

            // 4-6. Deploy, daemon, bridge
            foreach (var r in await CheckHostAsync(shell, config, ct)) Report(r);
            Report(await CheckDeployAsync(shell, remoteRid, dotnetVersion, "on remote host", ct));
            Report(await CheckDaemonAsync(shell, ct));
            Report(await CheckBridgeAsync(config, ct));
        }

        return results;
    }

    /// <summary>
    /// PowerShell remoting: the questions a failed connect asks (<see cref="PowerShell.Remoting.PsRemoteConnector.ExplainAsync"/>),
    /// asked before one. Nothing is changed on either computer. A sign-in is tried only when it needs no password.
    /// </summary>
    private static async Task<List<DiagnosticResult>> DiagnosePsRemoteAsync(
        PsRemoteTransportConfig config, IProgress<DiagnosticResult> progress, CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();
        void Report(DiagnosticResult r) { results.Add(r); progress.Report(r); }
        static DiagnosticResult Needs(HostSetupProblem p, IReadOnlyList<string>? terminal) =>
            new("remoting", DiagnosticStatus.Error, $"Setup needed: {p.Reason}" + (p.Opens is null ? "" : $". The command {p.Opens}."),
                p.Command is null ? p.Advice : $"Run this on {p.RunOn ?? "the host"}, then try again:")
            { Command = p.Command, Terminal = p.RunOn is null ? terminal : null };

        if (config.EffectiveTransport == PsRemoteTransport.Ssh)
        {
            var answer = await BeagleTerm.PowerShell.Remoting.PsRemoteSshProbe.AskAsync(config, ct);
            if (answer is null)
            {
                Report(new DiagnosticResult("ssh", DiagnosticStatus.Error,
                    $"{config.HostLabel} could not be asked over SSH: it is unreachable, or refused your key (remoting over SSH uses keys, not passwords)"));
                return results;
            }
            Report(new DiagnosticResult("ssh", DiagnosticStatus.Ok, $"Signed in to {config.HostLabel} over SSH"));
            Report(BeagleTerm.PowerShell.Remoting.PsRemoteSshProbe.Judge(answer,
                    subsystemRefused: await BeagleTerm.PowerShell.Remoting.PsRemoteSshProbe.SubsystemRefusedAsync(config, ct)) is { } problem
                ? Needs(problem, HostTerminal.For(config, problem.Command))
                : new DiagnosticResult("remoting", DiagnosticStatus.Ok, "PowerShell is installed there and runs"));
            return results;
        }

        if (!BeagleTerm.PowerShell.Remoting.PsRemoteConnector.WsmanSupported)
        {
            Report(new DiagnosticResult("remoting", DiagnosticStatus.Error, "WinRM remoting needs BeagleTerm's session server to run on Windows",
                "Use transport=ssh, or open the session from a Windows computer"));
            return results;
        }
        switch (await BeagleTerm.PowerShell.Remoting.PsRemoteWinRm.TryPortAsync(config.Hostname, config.EffectivePort, ct))
        {
            case BeagleTerm.PowerShell.Remoting.PsRemoteWinRm.Port.Refused:
                Report(Needs(BeagleTerm.PowerShell.Remoting.PsRemoteWinRm.NotListening(config), null));
                return results;
            case BeagleTerm.PowerShell.Remoting.PsRemoteWinRm.Port.NoAnswer:
                Report(Needs(BeagleTerm.PowerShell.Remoting.PsRemoteWinRm.Blocked(config), null));
                return results;
            case BeagleTerm.PowerShell.Remoting.PsRemoteWinRm.Port.Unknown:
                Report(new DiagnosticResult("winrm", DiagnosticStatus.Error, $"{config.HostLabel} could not be reached: check the name, DNS or VPN"));
                return results;
        }
        Report(new DiagnosticResult("winrm", DiagnosticStatus.Ok, $"{config.HostLabel} answers on port {config.EffectivePort}"));

        if (config.Credential != PsRemoteCredentialKind.Default)
        {
            Report(new DiagnosticResult("remoting", DiagnosticStatus.Warning, "The sign-in was not checked: this connection uses a password"));
            return results;
        }
        try
        {
            using var runspace = await BeagleTerm.PowerShell.Remoting.PsRemoteConnector.OpenAsync(config, null, ct);
            Report(new DiagnosticResult("remoting", DiagnosticStatus.Ok, "Signed in and opened a PowerShell session"));
        }
        catch (BeagleTerm.PowerShell.Remoting.PsRemoteException ex)
        {
            Report(ex.Setup is { } setup ? Needs(setup, null) : new DiagnosticResult("remoting", DiagnosticStatus.Error, ex.Message));
        }
        return results;
    }

    private async Task<List<DiagnosticResult>> DiagnoseWslAsync(
        WslTransportConfig config,
        IProgress<DiagnosticResult> progress,
        CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();

        void Report(DiagnosticResult r) { results.Add(r); progress.Report(r); }

        // 1-2. WSL itself, and the distro — asked of WslHealth, the one owner of that question (forced: the user
        // asked to diagnose, so a cached answer is not good enough). Its sentences are composed from the state and
        // a validated code, never from what wsl.exe printed, and they say what to do.
        var health = await WslHealth.CheckDistroAsync(config.Distro, force: true, ct: ct);
        var took = $" ({health.Elapsed.TotalSeconds:0.0}s)";
        switch (health.State)
        {
            case WslHealthState.NotInstalled:
            case WslHealthState.NotResponding:
            case WslHealthState.ServiceError:
                Report(new DiagnosticResult("wsl-installed", DiagnosticStatus.Error, health.UserMessage + took));
                return results;
            default:
                Report(new DiagnosticResult("wsl-installed", DiagnosticStatus.Ok,
                    $"WSL is installed and answering{took}"));
                break;
        }

        if (health.State is WslHealthState.DistroMissing or WslHealthState.NoDistros)
        {
            var others = health.Distros.Count > 0
                ? " Installed: " + string.Join(", ", health.Distros.Select(WslHealth.SafeDistro).Take(20)) + "."
                : "";
            Report(new DiagnosticResult("distro", DiagnosticStatus.Error, health.UserMessage + others));
            return results;
        }
        Report(new DiagnosticResult("distro", DiagnosticStatus.Ok, config.Distro is null
            ? "Using the default WSL distro"
            : $"Distro '{WslHealth.SafeDistro(config.Distro)}' found"));

        HostShell shell = (script, token) => RunWslCmdAsync(config.Distro, script, token);

        // A WSL distro runs on this machine's architecture.
        var targetRid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "linux-arm64",
            _ => "linux-x64"
        };

        // Not a reported stage here, but it selects which payload the deploy check judges, so a
        // failed probe falls through to self-contained exactly as the connect does.
        var dotnetVersion = "MISSING";
        try { dotnetVersion = await ProbeDotnetVersionAsync(shell, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }

        // 3-5. Deploy, daemon, bridge
        foreach (var r in await CheckHostAsync(shell, config, ct)) Report(r);
        Report(await CheckDeployAsync(shell, targetRid, dotnetVersion, "in WSL", ct));
        Report(await CheckDaemonAsync(shell, ct));
        Report(await CheckBridgeAsync(config, ct));

        return results;
    }

    /// <summary>
    /// The host's dotnet version by the connect path's own probe
    /// (<see cref="RemoteConnectionBase.RemoteDotnetProbeScript"/>), or <c>MISSING</c>.
    /// </summary>
    private static async Task<string> ProbeDotnetVersionAsync(HostShell shell, CancellationToken ct)
    {
        var output = await shell(RemoteConnectionBase.RemoteDotnetProbeScript + "true", ct);
        const string key = "DOTNET_VERSION=";
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(key, StringComparison.Ordinal))
                return trimmed[key.Length..] is { Length: > 0 } version ? version : "MISSING";
        }
        return "MISSING";
    }

    /// <summary>
    /// What the host has for the session server (<see cref="HostPreflight"/>, read-only): the reason it cannot
    /// run, or a row for each thing it runs without. Works either way for the rows, so those are never errors.
    /// </summary>
    private static async Task<IReadOnlyList<DiagnosticResult>> CheckHostAsync(HostShell shell, TransportConfig config, CancellationToken ct)
    {
        try
        {
            return InterpretHost(await shell(HostPreflight.Script(RemoteHostLayout.Current, readOnly: true), ct), config);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [new DiagnosticResult("host", DiagnosticStatus.Warning, "Could not check what the host has installed")];
        }
    }

    internal static IReadOnlyList<DiagnosticResult> InterpretHost(string output, TransportConfig? config)
    {
        var verdict = HostPreflight.Judge(output, arm64: ServerDeployment.FindEmbeddedServerDir("linux-arm64") is not null);
        if (ReferenceEquals(verdict, HostPreflight.Verdict.Unknown))
            return [new DiagnosticResult("host", DiagnosticStatus.Warning, "Could not check what the host has installed")];

        var results = new List<DiagnosticResult>
        {
            verdict.Problem is { } problem
                ? new DiagnosticResult("host", DiagnosticStatus.Error, $"Setup needed: {problem.Reason}",
                    problem.Command is null ? problem.Advice : "Run this on the host, then try again:")
                    { Command = problem.Command, Terminal = HostTerminal.For(config, problem.Command) }
                : new DiagnosticResult("host", DiagnosticStatus.Ok, "The host has what the session server needs"),
        };
        foreach (var limit in verdict.Limits)
        {
            var command = HostSetup.PackageFor(limit.Needs, verdict.Os) is { } package
                ? HostSetup.InstallCommand(verdict.Os.Packages, package) : null;
            results.Add(new DiagnosticResult(limit.Token, DiagnosticStatus.Warning,
                $"{limit.Name} not found, so {limit.Effect}. Everything else works, and your own programs are not affected.",
                command is null
                    ? $"For full support, install {limit.Needs} with the host's package manager"
                    : "For full support, run this on the host. It takes effect when the session server next starts:")
                { Command = command, Terminal = HostTerminal.For(config, command) });
        }
        if (verdict.ServerStartedWithoutIcu && verdict.Limits.All(l => l.Token != "icu"))
            results.Add(new DiagnosticResult("icu", DiagnosticStatus.Warning,
                "ICU is installed now; the running session server started without it and uses it when it next starts"));
        return results;
    }

    /// <summary>
    /// Is the payload a connect would deploy already on the host? Selection and hash come from
    /// <see cref="ServerDeployment"/>, the same resolver the connect path uses (.hash sidecar,
    /// then recompute) — the doctor must predict what the connection will do, not second-guess it.
    /// </summary>
    private static async Task<DiagnosticResult> CheckDeployAsync(
        HostShell shell, string rid, string dotnetVersion, string where, CancellationToken ct)
    {
        try
        {
            var (embeddedDir, useFd) = ServerDeployment.SelectEmbeddedServer(rid, dotnetVersion);

            if (embeddedDir is null)
            {
                var exists = (await shell(
                    $"test -f ~/{RemoteServerDir}/{RemoteServerBinary} && echo EXISTS || echo MISSING", ct)).Trim();
                // Present-but-unverifiable is a warning on every transport. The WSL copy of this
                // check called it Ok, so a stale binary there was reported as healthy.
                return exists == "EXISTS"
                    ? new DiagnosticResult("deploy", DiagnosticStatus.Warning,
                        "Server binary present but no embedded build to verify version against",
                        "Rebuild and redeploy: scripts/build.sh && scripts/deploy.sh",
                        "redeploy")
                    : new DiagnosticResult("deploy", DiagnosticStatus.Error,
                        $"No server binary {where} and no embedded build for {rid}",
                        "Run scripts/build.sh first, then reconnect to auto-deploy",
                        "redeploy");
            }

            if (!File.Exists(Path.Combine(embeddedDir, "BeagleTerm.SessionServer.dll")))
            {
                return new DiagnosticResult("deploy", DiagnosticStatus.Error,
                    "Local embedded server DLL not found; cannot verify remote deployment");
            }

            var versionFile = $"~/{RemoteServerDir}/" + (useFd ? ".version-fd" : ".version");
            var remoteHash = (await shell($"cat {versionFile} 2>/dev/null || echo MISSING", ct)).Trim();
            var localHash = ServerDeployment.ResolveLocalVersionHash(rid, useFd);

            if (remoteHash == localHash)
            {
                return new DiagnosticResult("deploy", DiagnosticStatus.Ok,
                    $"Server deployed and up to date ({(useFd ? "framework-dependent" : "self-contained")})");
            }

            return new DiagnosticResult("deploy", DiagnosticStatus.Warning,
                remoteHash == "MISSING"
                    ? $"Server not deployed {where}"
                    : "Server version mismatch (local differs from remote)",
                "Redeploy server binaries",
                "redeploy");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("deploy", DiagnosticStatus.Error,
                $"Deploy check failed: {ex.Message}",
                "Redeploy server binaries",
                "redeploy");
        }
    }

    private static async Task<DiagnosticResult> CheckDaemonAsync(HostShell shell, CancellationToken ct)
    {
        try
        {
            return InterpretDaemonStatus((await shell(DaemonStatusScript, ct)).Trim());
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("daemon", DiagnosticStatus.Error,
                $"Daemon check failed: {ex.Message}",
                "Restart daemon",
                "restart-daemon");
        }
    }

    /// <summary>
    /// Probes the bridge that is ALREADY open to the host, and never opens one. A diagnosis is
    /// read-only: only a fix the user picks (<see cref="FixAsync"/>) may connect, deploy or start
    /// anything.
    ///
    /// <para>
    /// This used to call <see cref="ISessionBridgeManager.GetOrCreateBridgeAsync"/> — a full
    /// bootstrap (deploy, daemon start) on the very host under diagnosis. On a host whose bootstrap
    /// was failing that probe failed the same way and raised <c>BootstrapFailed</c>, which runs the
    /// background doctor: every diagnosis started the next (one host logged ~346 runs in 30s).
    /// <c>BackgroundDoctorGate</c> damped the storm; this removes its cause.
    /// </para>
    /// </summary>
    internal async Task<DiagnosticResult> CheckBridgeAsync(TransportConfig config, CancellationToken ct)
    {
        try
        {
            var manager = RequireManager(config);
            if (!manager.CanReportConnectedBridge)
            {
                // A manager that cannot say what is connected cannot be asked without connecting.
                return new DiagnosticResult("bridge", DiagnosticStatus.Warning,
                    "Bridge state unknown: checking it would start a connection, so it was not checked",
                    "Reconnect", "restart-daemon");
            }

            if (manager.TryGetConnectedBridge(config) is not { } bridge)
            {
                return new DiagnosticResult("bridge", DiagnosticStatus.Warning,
                    "Not connected: no bridge to this host is open (nothing was started to check)",
                    "Connect now (deploys and starts the daemon if needed)", "restart-daemon");
            }

            // No duration cap of its own: the bridge's per-request deadline is on SILENCE, restarted
            // by the daemon's $/progress heartbeat. A fixed 15s cap here reported a busy daemon
            // (answering slowly, heartbeating all the while) as a failed bridge.
            var ping = await bridge.SendRequestAsync("session.list", ct: ct);
            return ping.IsError
                ? new DiagnosticResult("bridge", DiagnosticStatus.Error,
                    $"Bridge responded with error: {ping.Error?.Message ?? "unknown"}")
                : new DiagnosticResult("bridge", DiagnosticStatus.Ok,
                    "Bridge connected and responding");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("bridge", DiagnosticStatus.Error,
                $"Bridge health check failed: {ex.Message}",
                "Restart daemon and reconnect",
                "restart-daemon");
        }
    }

    /// <summary>
    /// Execute a fix action on a connection. Returns a result describing whether the fix
    /// succeeded.
    /// </summary>
    public async Task<DiagnosticResult> FixAsync(
        TransportConfig config, string fixAction, CancellationToken ct = default)
    {
        return fixAction switch
        {
            // Both are a fresh connect: bootstrap deploys on a hash mismatch and starts a daemon
            // that is not running. They differ in how long that may take and in what they report.
            "redeploy" => await ReconnectAsync(config, TimeSpan.FromSeconds(60),
                "Server redeployed and connection re-established", "Redeploy failed", ct),
            "restart-daemon" => await ReconnectAsync(config, TimeSpan.FromSeconds(30),
                "Daemon restarted and connection re-established", "Daemon restart failed", ct),
            "clean-socket" => await CleanSocketAsync(config, ct),
            _ => new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Unknown fix action: {fixAction}")
        };
    }

    private async Task<DiagnosticResult> ReconnectAsync(
        TransportConfig config, TimeSpan budget, string succeeded, string failed, CancellationToken ct)
    {
        try
        {
            var manager = RequireManager(config);
            // A full bootstrap on a fresh bridge — as a REPLACEMENT, never remove-then-connect:
            // the sessions on the old bridge are told it went and re-attach to the new one when
            // it is announced. Removing it quietly left every pane on that host holding a
            // disposed connection that nothing would ever re-attach.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(budget);
            await manager.ReplaceBridgeAsync(config, cts.Token);
            return new DiagnosticResult("fix", DiagnosticStatus.Ok, succeeded);
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error, $"{failed}: {ex.Message}");
        }
    }

    private async Task<DiagnosticResult> CleanSocketAsync(TransportConfig config, CancellationToken ct)
    {
        try
        {
            var (shell, owner) = await OpenShellAsync(config, ct);
            using (owner)
            {
                var outcome = (await shell(CleanSocketScript, ct)).Trim();
                return outcome == "KEPT"
                    ? new DiagnosticResult("fix", DiagnosticStatus.Warning,
                        "Socket left in place: it is not provably stale, and a live daemon may own it.")
                    : new DiagnosticResult("fix", DiagnosticStatus.Ok,
                        "Stale socket cleaned. Reconnect to start a fresh daemon.");
            }
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Socket cleanup failed: {ex.Message}");
        }
    }

    private ISessionBridgeManager RequireManager(TransportConfig config)
        => _managerFor(config)
           ?? throw new InvalidOperationException($"No connection manager serves a {config.Kind} connection");

    /// <summary>
    /// How the doctor reaches a host before (or without) a bridge. The one place it differs by
    /// transport. The returned owner, when any, holds the connection the shell runs over.
    /// </summary>
    private static async Task<(HostShell Shell, IDisposable? Owner)> OpenShellAsync(
        TransportConfig config, CancellationToken ct)
    {
        switch (config)
        {
            case WorkspaceTransportConfig workspace:
                var client = await ConnectSshAsync(workspace, ct);
                return ((script, token) => RunSshAsync(client, script, token), client);
            case WslTransportConfig wsl:
                return ((script, token) => RunWslCmdAsync(wsl.Distro, script, token), null);
            default:
                throw new InvalidOperationException($"A {config.Kind} connection has no host shell to diagnose");
        }
    }

    /// <summary>
    /// Connects exactly as the connect being diagnosed does — the same builder
    /// (<see cref="SshSettingsBuilder.CreateClientAsync"/>), so <c>~/.ssh/config</c>'s HostName,
    /// User, ProxyJump and <c>Match exec</c> apply, with the same isolated known-hosts handling.
    /// It built its own <c>user@host:port</c> settings and read no config at all, so it could probe
    /// a different route than the connect it was diagnosing — or, for an alias, no host at all.
    /// No prompter: a doctor run has nobody to ask.
    /// </summary>
    internal static async Task<SshClient> ConnectSshAsync(WorkspaceTransportConfig config, CancellationToken ct)
    {
        var client = await SshSettingsBuilder.CreateClientAsync(config, prompter: null, ct).ConfigureAwait(false);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(SshConnectTimeout);
            await client.ConnectAsync(connectCts.Token);
            return client;
        }
        catch
        {
            // ConnectAsync can throw after `new SshClient`; nobody else holds it to dispose.
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Run a script over an existing SSH client. Wrapped for <c>sh</c> like every other command
    /// the SSH transport sends: an exec channel runs in the account's LOGIN shell, and these
    /// scripts are POSIX — <c>${VAR:+…}</c> does not parse under fish or tcsh.
    /// </summary>
    private static async Task<string> RunSshAsync(SshClient client, string commandText, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);

        using var process = await client.ExecuteAsync(
            WorkspaceConnection.WrapForLoginShell(commandText), cts.Token);
        var (stdout, _) = await process.ReadToEndAsStringAsync(readStdout: true, readStderr: false, cts.Token);

        var exitCode = await process.GetExitCodeAsync(cts.Token);

        if (exitCode != 0)
            throw new InvalidOperationException(
                $"SSH command failed (exit {exitCode}): {stdout}");

        return stdout;
    }

    /// <summary>Run a command inside WSL via wsl.exe.</summary>
    private static async Task<string> RunWslCmdAsync(string? distro, string commandText, CancellationToken ct)
    {
        var args = new List<string>();
        if (distro is not null) { args.Add("-d"); args.Add(distro); }
        args.Add("-e");
        args.Add("sh");
        args.Add("-c");
        args.Add(commandText);

        // WslCli decodes both streams: a wsl.exe failure (bad distro, WSL not running) is its OWN
        // output and therefore UTF-16LE, which read as UTF-8 reached the user spaced out.
        var (exitCode, stdout, stderr) = await WslCli.RunCapturedAsync(args, CommandTimeout, ct);

        if (exitCode != 0)
        {
            // Non-zero exit is a failure even with empty stderr — don't return stdout as success.
            var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim()
                : !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim()
                : "(no output)";
            throw new InvalidOperationException($"WSL command failed (exit {exitCode}): {detail}");
        }

        return stdout;
    }
}
