using System.Diagnostics;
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
    string? FixAction = null);

/// <summary>
/// Runs structured diagnostic checks against SSH/workspace and WSL connections.
/// Each check produces a <see cref="DiagnosticResult"/> streamed to the caller via
/// <see cref="IProgress{DiagnosticResult}"/>. The service is stateless; create one
/// per doctor invocation.
/// </summary>
internal sealed class ConnectionDoctor
{
    private const string RemoteServerDir = ".beagle-term";
    private const string RemoteServerBinary = "workspace-server";
    private const string RemoteServerDll = "BeagleTerm.SessionServer.dll";

    private static readonly TimeSpan SshConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Run all diagnostic checks for a workspace (SSH) connection.
    /// Results are reported incrementally via <paramref name="progress"/>.
    /// Returns the complete list when done.
    /// </summary>
    public async Task<List<DiagnosticResult>> DiagnoseWorkspaceAsync(
        WorkspaceTransportConfig config,
        IProgress<DiagnosticResult> progress,
        CancellationToken ct = default)
    {
        var results = new List<DiagnosticResult>();

        void Report(DiagnosticResult r) { results.Add(r); progress.Report(r); }

        // 1. SSH connectivity
        SshClient? client = null;
        try
        {
            var username = config.Username ?? Environment.UserName;
            var credentials = await SshAuthBuilder.BuildAsync(
                config.AuthMethod, config.IdentityFiles, null,
                $"{username}@{config.Hostname}");

            var settings = new SshClientSettings($"{username}@{config.Hostname}:{config.Port}")
            {
                ConnectTimeout = SshConnectTimeout,
                AutoConnect = false,
                // OpenSSH accept-new (TOFU): trust first-seen host keys, refuse changed ones.
                HostAuthentication = SshHostKeyPolicy.AcceptNew,
                UpdateKnownHostsFileAfterAuthentication = true
            };
            SshSettingsBuilder.ApplyIsolatedKnownHosts(settings);

            if (credentials.Count > 0)
                settings.Credentials = credentials;

            client = new SshClient(settings);
            await client.ConnectAsync(ct);

            Report(new DiagnosticResult("ssh", DiagnosticStatus.Ok,
                $"Connected as {username}@{config.Hostname}:{config.Port}"));
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("ssh", DiagnosticStatus.Error,
                $"SSH connection failed: {ex.Message}"));
            // Dispose the half-open client: ConnectAsync can throw after `new SshClient`, and the
            // early return here bypasses the try/finally below that normally disposes it.
            client?.Dispose();
            return results;
        }

        // Wrap remaining checks in try-finally to ensure SSH client cleanup.
        string? remoteRid = null;
        try
        {
        // 2. Architecture
        try
        {
            var arch = (await RunSshAsync(client, "uname -m", ct)).Trim();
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
        bool hasDotnet;
        try
        {
            var dotnetVersion = (await RunSshAsync(client,
                "dotnet --version 2>/dev/null || echo MISSING", ct)).Trim();
            hasDotnet = Utilities.ServerDeployment.IsDotNetCompatible(dotnetVersion);
            if (hasDotnet)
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
            hasDotnet = false;
            Report(new DiagnosticResult("dotnet", DiagnosticStatus.Warning,
                $"Could not check .NET runtime: {ex.Message}"));
        }

        // 4. Server deployed
        try
        {
            var fdDir = hasDotnet
                ? Utilities.ServerDeployment.FindEmbeddedServerDir(remoteRid!, frameworkDependent: true)
                : null;
            var useFd = fdDir is not null;
            var embeddedDir = fdDir
                ?? Utilities.ServerDeployment.FindEmbeddedServerDir(remoteRid!);

            var home = (await RunSshAsync(client, "echo $HOME", ct)).Trim();
            var remoteDir = $"{home}/{RemoteServerDir}";
            var versionFile = $"{remoteDir}/" + (useFd ? ".version-fd" : ".version");

            var remoteHash = (await RunSshAsync(client,
                $"cat {versionFile} 2>/dev/null || echo MISSING", ct)).Trim();

            if (embeddedDir is not null)
            {
                var embeddedDll = Path.Combine(embeddedDir, "BeagleTerm.SessionServer.dll");
                if (File.Exists(embeddedDll))
                {
                    var localHash = ServerVersionHash.Compute(embeddedDll);
                    if (remoteHash == localHash)
                    {
                        Report(new DiagnosticResult("deploy", DiagnosticStatus.Ok,
                            $"Server deployed and up to date ({(useFd ? "framework-dependent" : "self-contained")})"));
                    }
                    else
                    {
                        Report(new DiagnosticResult("deploy", DiagnosticStatus.Warning,
                            remoteHash == "MISSING"
                                ? "Server not deployed on remote host"
                                : "Server version mismatch (local differs from remote)",
                            "Redeploy server binaries",
                            "redeploy"));
                    }
                }
                else
                {
                    Report(new DiagnosticResult("deploy", DiagnosticStatus.Error,
                        "Local embedded server DLL not found; cannot verify remote deployment"));
                }
            }
            else
            {
                var exists = (await RunSshAsync(client,
                    $"test -f ~/{RemoteServerDir}/{RemoteServerBinary} && echo EXISTS || echo MISSING", ct)).Trim();
                if (exists == "EXISTS")
                {
                    Report(new DiagnosticResult("deploy", DiagnosticStatus.Warning,
                        "Server binary present but no embedded build to verify version against",
                        "Rebuild and redeploy: scripts/build.sh && scripts/deploy.sh",
                        "redeploy"));
                }
                else
                {
                    Report(new DiagnosticResult("deploy", DiagnosticStatus.Error,
                        $"No server binary on remote host and no embedded build for {remoteRid}",
                        "Run scripts/build.sh first, then reconnect to auto-deploy",
                        "redeploy"));
                }
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("deploy", DiagnosticStatus.Error,
                $"Deploy check failed: {ex.Message}",
                "Redeploy server binaries",
                "redeploy"));
        }

        // 5. Daemon status
        try
        {
            var daemonCheck = (await RunSshAsync(client,
                "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
                "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
                "SOCK=\"$_BD/session-server.sock\"; " +
                "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
                "if [ -S \"$SOCK\" ]; then " +
                "  if [ -n \"$_PID\" ] && kill -0 \"$_PID\" 2>/dev/null; then " +
                "    echo \"RUNNING:$_PID\"; " +
                "  else echo STALE; fi; " +
                "else echo STOPPED; fi", ct)).Trim();

            if (daemonCheck.StartsWith("RUNNING:"))
            {
                var pid = daemonCheck["RUNNING:".Length..];
                Report(new DiagnosticResult("daemon", DiagnosticStatus.Ok,
                    $"Daemon running (PID {pid})"));
            }
            else if (daemonCheck == "STALE")
            {
                Report(new DiagnosticResult("daemon", DiagnosticStatus.Warning,
                    "Stale socket found (daemon crashed); socket needs cleanup",
                    "Clean stale socket and restart daemon",
                    "clean-socket"));
            }
            else
            {
                Report(new DiagnosticResult("daemon", DiagnosticStatus.Warning,
                    "Daemon not running",
                    "Start daemon (will happen automatically on next connect)",
                    "restart-daemon"));
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("daemon", DiagnosticStatus.Error,
                $"Daemon check failed: {ex.Message}",
                "Restart daemon",
                "restart-daemon"));
        }

        // 6. Bridge health
        try
        {
            var manager = WorkspaceConnectionManager.Default;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var bridge = await manager.GetOrCreateAsync(config, cts.Token);
            var ping = await bridge.SendRequestAsync("session.list", ct: cts.Token);
            if (ping.IsError)
            {
                Report(new DiagnosticResult("bridge", DiagnosticStatus.Error,
                    $"Bridge responded with error: {ping.Error?.Message ?? "unknown"}"));
            }
            else
            {
                Report(new DiagnosticResult("bridge", DiagnosticStatus.Ok,
                    "Bridge connected and responding"));
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("bridge", DiagnosticStatus.Error,
                $"Bridge health check failed: {ex.Message}",
                "Restart daemon and reconnect",
                "restart-daemon"));
        }

        } // end outer try
        finally
        {
            client.Dispose();
        }

        return results;
    }

    /// <summary>
    /// Run all diagnostic checks for a WSL connection.
    /// Results are reported incrementally via <paramref name="progress"/>.
    /// Returns the complete list when done.
    /// </summary>
    public async Task<List<DiagnosticResult>> DiagnoseWslAsync(
        WslTransportConfig config,
        IProgress<DiagnosticResult> progress,
        CancellationToken ct = default)
    {
        var results = new List<DiagnosticResult>();

        void Report(DiagnosticResult r) { results.Add(r); progress.Report(r); }

        // 1. WSL installed
        try
        {
            var (exitCode, stdout, _) = await RunProcessAsync("wsl.exe", ["--status"], ct);
            if (exitCode == 0)
            {
                Report(new DiagnosticResult("wsl-installed", DiagnosticStatus.Ok,
                    "WSL is installed"));
            }
            else
            {
                Report(new DiagnosticResult("wsl-installed", DiagnosticStatus.Error,
                    "WSL not installed or not functioning"));
                return results;
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("wsl-installed", DiagnosticStatus.Error,
                $"Cannot run wsl.exe: {ex.Message}"));
            return results;
        }

        // 2. Distro exists
        if (config.Distro is not null)
        {
            try
            {
                var (_, stdout, _) = await RunProcessAsync("wsl.exe", ["-l", "-q"], ct);
                var distros = stdout.Replace("\0", "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(d => !string.IsNullOrWhiteSpace(d))
                    .ToList();

                if (distros.Any(d => d.Equals(config.Distro, StringComparison.OrdinalIgnoreCase)))
                {
                    Report(new DiagnosticResult("distro", DiagnosticStatus.Ok,
                        $"Distro '{config.Distro}' found"));
                }
                else
                {
                    Report(new DiagnosticResult("distro", DiagnosticStatus.Error,
                        $"Distro '{config.Distro}' not found. Available: {string.Join(", ", distros)}"));
                    return results;
                }
            }
            catch (Exception ex)
            {
                Report(new DiagnosticResult("distro", DiagnosticStatus.Error,
                    $"Failed to list WSL distros: {ex.Message}"));
                return results;
            }
        }
        else
        {
            Report(new DiagnosticResult("distro", DiagnosticStatus.Ok,
                "Using default WSL distro"));
        }

        // 3. Server deployed
        try
        {
            var targetRid = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "linux-arm64",
                _ => "linux-x64"
            };

            var dotnetVersion = (await RunWslCmdAsync(config.Distro,
                "dotnet --version 2>/dev/null || echo MISSING", ct)).Trim();
            var hasDotnet = Utilities.ServerDeployment.IsDotNetCompatible(dotnetVersion);
            var useFd = hasDotnet &&
                Utilities.ServerDeployment.FindEmbeddedServerDir(targetRid, frameworkDependent: true) != null;
            var embeddedDir = useFd
                ? Utilities.ServerDeployment.FindEmbeddedServerDir(targetRid, frameworkDependent: true)
                : Utilities.ServerDeployment.FindEmbeddedServerDir(targetRid);

            var versionFile = $"~/{RemoteServerDir}/" + (useFd ? ".version-fd" : ".version");
            var remoteHash = (await RunWslCmdAsync(config.Distro,
                $"cat {versionFile} 2>/dev/null || echo MISSING", ct)).Trim();

            if (embeddedDir is not null)
            {
                var embeddedDll = Path.Combine(embeddedDir, "BeagleTerm.SessionServer.dll");
                if (File.Exists(embeddedDll))
                {
                    var localHash = ServerVersionHash.Compute(embeddedDll);
                    if (remoteHash == localHash)
                    {
                        Report(new DiagnosticResult("deploy", DiagnosticStatus.Ok,
                            $"Server deployed and up to date ({(useFd ? "framework-dependent" : "self-contained")})"));
                    }
                    else
                    {
                        Report(new DiagnosticResult("deploy", DiagnosticStatus.Warning,
                            remoteHash == "MISSING"
                                ? "Server not deployed in WSL"
                                : "Server version mismatch",
                            "Redeploy server binaries",
                            "redeploy"));
                    }
                }
                else
                {
                    Report(new DiagnosticResult("deploy", DiagnosticStatus.Error,
                        "Local embedded server DLL not found"));
                }
            }
            else
            {
                var exists = (await RunWslCmdAsync(config.Distro,
                    $"test -f ~/{RemoteServerDir}/{RemoteServerBinary} && echo EXISTS || echo MISSING", ct)).Trim();
                if (exists == "EXISTS")
                {
                    Report(new DiagnosticResult("deploy", DiagnosticStatus.Ok,
                        "Server binary present (no local build to verify version)"));
                }
                else
                {
                    Report(new DiagnosticResult("deploy", DiagnosticStatus.Error,
                        $"No server binary in WSL and no embedded build for {targetRid}",
                        "Run scripts/build.sh first",
                        "redeploy"));
                }
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("deploy", DiagnosticStatus.Error,
                $"Deploy check failed: {ex.Message}",
                "Redeploy server binaries",
                "redeploy"));
        }

        // 4. Daemon status
        try
        {
            var daemonCheck = (await RunWslCmdAsync(config.Distro,
                "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
                "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
                "SOCK=\"$_BD/session-server.sock\"; " +
                "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
                "if [ -S \"$SOCK\" ]; then " +
                "  if [ -n \"$_PID\" ] && kill -0 \"$_PID\" 2>/dev/null; then " +
                "    echo \"RUNNING:$_PID\"; " +
                "  else echo STALE; fi; " +
                "else echo STOPPED; fi", ct)).Trim();

            if (daemonCheck.StartsWith("RUNNING:"))
            {
                var pid = daemonCheck["RUNNING:".Length..];
                Report(new DiagnosticResult("daemon", DiagnosticStatus.Ok,
                    $"Daemon running (PID {pid})"));
            }
            else if (daemonCheck == "STALE")
            {
                Report(new DiagnosticResult("daemon", DiagnosticStatus.Warning,
                    "Stale socket found (daemon crashed); socket needs cleanup",
                    "Clean stale socket and restart daemon",
                    "clean-socket"));
            }
            else
            {
                Report(new DiagnosticResult("daemon", DiagnosticStatus.Warning,
                    "Daemon not running",
                    "Start daemon (will happen automatically on next connect)",
                    "restart-daemon"));
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("daemon", DiagnosticStatus.Error,
                $"Daemon check failed: {ex.Message}",
                "Restart daemon",
                "restart-daemon"));
        }

        // 5. Bridge health
        try
        {
            var manager = WslConnectionManager.Default;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var bridge = await manager.GetOrCreateBridgeAsync(config, cts.Token);
            var ping = await bridge.SendRequestAsync("session.list", ct: cts.Token);
            if (ping.IsError)
            {
                Report(new DiagnosticResult("bridge", DiagnosticStatus.Error,
                    $"Bridge responded with error: {ping.Error?.Message ?? "unknown"}"));
            }
            else
            {
                Report(new DiagnosticResult("bridge", DiagnosticStatus.Ok,
                    "Bridge connected and responding"));
            }
        }
        catch (Exception ex)
        {
            Report(new DiagnosticResult("bridge", DiagnosticStatus.Error,
                $"Bridge health check failed: {ex.Message}",
                "Restart daemon and reconnect",
                "restart-daemon"));
        }

        return results;
    }

    /// <summary>
    /// Execute a fix action on a workspace connection. Returns a result describing
    /// whether the fix succeeded.
    /// </summary>
    public async Task<DiagnosticResult> FixWorkspaceAsync(
        WorkspaceTransportConfig config, string fixAction, CancellationToken ct = default)
    {
        return fixAction switch
        {
            "redeploy" => await RedeployWorkspaceAsync(config, ct),
            "restart-daemon" => await RestartDaemonSshAsync(config, ct),
            "clean-socket" => await CleanSocketSshAsync(config, ct),
            _ => new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Unknown fix action: {fixAction}")
        };
    }

    /// <summary>
    /// Execute a fix action on a WSL connection.
    /// </summary>
    public async Task<DiagnosticResult> FixWslAsync(
        WslTransportConfig config, string fixAction, CancellationToken ct = default)
    {
        return fixAction switch
        {
            "redeploy" => await RedeployWslAsync(config, ct),
            "restart-daemon" => await RestartDaemonWslAsync(config, ct),
            "clean-socket" => await CleanSocketWslAsync(config, ct),
            _ => new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Unknown fix action: {fixAction}")
        };
    }

    private async Task<DiagnosticResult> RedeployWorkspaceAsync(
        WorkspaceTransportConfig config, CancellationToken ct)
    {
        try
        {
            // Remove the bridge so the next connect triggers a full bootstrap + deploy
            WorkspaceConnectionManager.Default.Remove(config);
            // Force reconnect which will auto-deploy
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            await WorkspaceConnectionManager.Default.GetOrCreateAsync(config, cts.Token);
            return new DiagnosticResult("fix", DiagnosticStatus.Ok,
                "Server redeployed and connection re-established");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Redeploy failed: {ex.Message}");
        }
    }

    private async Task<DiagnosticResult> RestartDaemonSshAsync(
        WorkspaceTransportConfig config, CancellationToken ct)
    {
        try
        {
            WorkspaceConnectionManager.Default.Remove(config);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            await WorkspaceConnectionManager.Default.GetOrCreateAsync(config, cts.Token);
            return new DiagnosticResult("fix", DiagnosticStatus.Ok,
                "Daemon restarted and connection re-established");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Daemon restart failed: {ex.Message}");
        }
    }

    private async Task<DiagnosticResult> CleanSocketSshAsync(
        WorkspaceTransportConfig config, CancellationToken ct)
    {
        SshClient? client = null;
        try
        {
            var username = config.Username ?? Environment.UserName;
            var credentials = await SshAuthBuilder.BuildAsync(
                config.AuthMethod, config.IdentityFiles, null,
                $"{username}@{config.Hostname}");

            var settings = new SshClientSettings($"{username}@{config.Hostname}:{config.Port}")
            {
                ConnectTimeout = SshConnectTimeout,
                AutoConnect = false,
                // OpenSSH accept-new (TOFU): trust first-seen host keys, refuse changed ones.
                HostAuthentication = SshHostKeyPolicy.AcceptNew,
                UpdateKnownHostsFileAfterAuthentication = true
            };
            SshSettingsBuilder.ApplyIsolatedKnownHosts(settings);

            if (credentials.Count > 0)
                settings.Credentials = credentials;

            client = new SshClient(settings);
            await client.ConnectAsync(ct);

            await RunSshAsync(client,
                "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
                "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
                "rm -f \"$_BD/session-server.sock\" \"$_BD/session-server.pid\"", ct);

            return new DiagnosticResult("fix", DiagnosticStatus.Ok,
                "Stale socket cleaned. Reconnect to start a fresh daemon.");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Socket cleanup failed: {ex.Message}");
        }
        finally
        {
            client?.Dispose();
        }
    }

    private async Task<DiagnosticResult> RedeployWslAsync(
        WslTransportConfig config, CancellationToken ct)
    {
        try
        {
            WslConnectionManager.Default.RemoveBridge(config);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            await WslConnectionManager.Default.GetOrCreateBridgeAsync(config, cts.Token);
            return new DiagnosticResult("fix", DiagnosticStatus.Ok,
                "Server redeployed and connection re-established");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Redeploy failed: {ex.Message}");
        }
    }

    private async Task<DiagnosticResult> RestartDaemonWslAsync(
        WslTransportConfig config, CancellationToken ct)
    {
        try
        {
            WslConnectionManager.Default.RemoveBridge(config);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            await WslConnectionManager.Default.GetOrCreateBridgeAsync(config, cts.Token);
            return new DiagnosticResult("fix", DiagnosticStatus.Ok,
                "Daemon restarted and connection re-established");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Daemon restart failed: {ex.Message}");
        }
    }

    private async Task<DiagnosticResult> CleanSocketWslAsync(
        WslTransportConfig config, CancellationToken ct)
    {
        try
        {
            await RunWslCmdAsync(config.Distro,
                "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
                "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
                "rm -f \"$_BD/session-server.sock\" \"$_BD/session-server.pid\"", ct);

            return new DiagnosticResult("fix", DiagnosticStatus.Ok,
                "Stale socket cleaned. Reconnect to start a fresh daemon.");
        }
        catch (Exception ex)
        {
            return new DiagnosticResult("fix", DiagnosticStatus.Error,
                $"Socket cleanup failed: {ex.Message}");
        }
    }

    /// <summary>Run a command over an existing SSH client.</summary>
    private static async Task<string> RunSshAsync(SshClient client, string commandText, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);

        using var process = await client.ExecuteAsync(commandText, cts.Token);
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

        var (exitCode, stdout, stderr) = await RunProcessAsync("wsl.exe", args, ct);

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

    /// <summary>Run a process and capture stdout/stderr.</summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName, IEnumerable<string> arguments, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {fileName}");

        try
        {
            // Read both streams concurrently — sequential reads deadlock when the process fills
            // the unread pipe's OS buffer (chatty stderr blocks the process before stdout drains).
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            await process.WaitForExitAsync(cts.Token);

            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            // Timed out (CommandTimeout) or the caller cancelled: kill the process so we don't
            // leak an abandoned wsl.exe that keeps running (and holding a WSL instance up).
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}
