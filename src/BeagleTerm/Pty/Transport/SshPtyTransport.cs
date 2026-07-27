using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Host-key verification policy for all outbound SSH connections. Mirrors OpenSSH
/// <c>StrictHostKeyChecking accept-new</c> (trust-on-first-use) against the standard
/// <c>~/.ssh/known_hosts</c> file (Tmds.Ssh's default known-hosts location):
///
/// <list type="bullet">
///   <item>A key already in known_hosts that matches → <c>Trusted</c>; Tmds.Ssh accepts
///     without invoking this delegate.</item>
///   <item>A host never seen before → <c>Unknown</c>; accept once and record it (TOFU), so a
///     future substituted key is detected.</item>
///   <item>A recorded key that no longer matches → <c>Changed</c>/<c>Revoked</c>/anything else →
///     REFUSE, before any credentials (including a password) are sent. This is the MITM defense
///     the previous unconditional <c>=> true</c> delegate lacked.</item>
/// </list>
///
/// To persist the first-seen key, the caller must also set
/// <c>UpdateKnownHostsFileAfterAuthentication = true</c> on the settings object.
/// </summary>
internal static class SshHostKeyPolicy
{
    public static ValueTask<bool> AcceptNew(HostAuthenticationContext ctx, CancellationToken ct)
        => ValueTask.FromResult(ctx.KnownHostResult == KnownHostResult.Unknown);
}

/// <summary>
/// SSH transport using Tmds.Ssh. Opens an interactive shell channel with PTY allocation.
/// Supports runtime resize (SetTerminalSize), exit code reporting, and signal sending.
/// Auth is resolved natively by Tmds.Ssh via ~/.ssh/config (including ProxyJump/Include).
/// Explicit credentials (key file, password) can be supplied via config overrides.
/// </summary>
public sealed class SshPtyTransport : IPtyTransport
{
    private readonly SshTransportConfig _config;
    private SshClient? _client;
    private RemoteProcess? _process;
    private int _disposed;
    private int _exitRaised;

    /// <summary>
    /// Set before calling StartAsync to provide a password or passphrase.
    /// For interactive prompting, the caller sets this via a TaskCompletionSource.
    /// </summary>
    public Func<string, Task<string>>? PasswordProvider { get; set; }

    public SshPtyTransport(SshTransportConfig config)
    {
        _config = config;
    }

    public int Pid => -1; // Remote PID not available through SSH channel
    private Stream? _readerStream;

    public Stream ReaderStream => _readerStream
        ?? throw new InvalidOperationException("Transport not started");
    public Stream WriterStream => _process?.StandardInputStream
        ?? throw new InvalidOperationException("Transport not started");
    public string TransportKind => "ssh";
    public string Host => _config.Username != null ? $"{_config.Username}@{_config.Hostname}" : _config.Hostname;

    public event EventHandler<int>? ProcessExited;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        var destination = SshDestinationBuilder.Build(_config);
        var explicitSettings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(_config, PasswordProvider)
            .ConfigureAwait(false);
        _client = explicitSettings is not null
            ? new SshClient(explicitSettings)
            : new SshClient(destination, SshSettingsBuilder.Build(_config, PasswordProvider));
        await _client.ConnectAsync(ct);

        // Open an interactive shell with PTY
        var execOptions = new ExecuteOptions
        {
            AllocateTerminal = true,
            TerminalType = "xterm-256color",
            TerminalWidth = options.Cols,
            TerminalHeight = options.Rows
        };

        _process = await _client.ExecuteShellAsync(execOptions, ct);
        // Detect exit via stdout EOF rather than a concurrent MonitorExitAsync: calling
        // GetExitStatusAsync *while a read is in flight* sets _skippingStdout and breaks
        // SshProcessStream reads (Tmds.Ssh 0.19). The OnStdoutEof callback fires only after
        // the final read returns 0, when getting the exit code is safe — so we can raise
        // ProcessExited promptly with the real code (previously it never fired, and exit
        // surfaced as null only at Dispose).
        _readerStream = new SshProcessStream(_process, OnStdoutEof);
    }

    private void OnStdoutEof()
    {
        _ = Task.Run(async () =>
        {
            if (Interlocked.Exchange(ref _exitRaised, 1) == 1) return;

            int exitCode;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                exitCode = await _process!.GetExitCodeAsync(cts.Token);
            }
            catch (Exception ex)
            {
                // Channel dropped before a clean exit status (e.g. connection lost):
                // surface a disconnect rather than a bogus exit code.
                Disconnected?.Invoke(this, new TransportDisconnectedEventArgs(
                    $"SSH channel closed without exit status: {ex.Message}", ex));
                return;
            }

            ProcessExited?.Invoke(this, exitCode);
        });
    }

    // Serialize resizes so concurrent fire-and-forget calls apply in call order
    // (last-write-wins). Mirrors DockerPtyTransport — a rapid window drag must not
    // leave the remote TTY at a stale size.
    private readonly SemaphoreSlim _resizeLock = new(1, 1);

    public void Resize(int cols, int rows)
    {
        _ = ResizeAsync(cols, rows);
    }

    private async Task ResizeAsync(int cols, int rows)
    {
        await _resizeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _process?.SetTerminalSize(cols, rows);
        }
        catch
        {
            // Ignore resize failures (process may have exited).
        }
        finally
        {
            _resizeLock.Release();
        }
    }

    public void Kill()
    {
        try
        {
            _process?.SendSignal("KILL");
        }
        catch
        {
            // Best effort -- process may have already exited
        }
    }

    public bool WaitForExit(int timeoutMs)
    {
        if (_process is null) return true;
        try
        {
            var task = _process.GetExitCodeAsync();
            return task.AsTask().Wait(timeoutMs);
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _process?.Dispose();
        _client?.Dispose();
    }
}

/// <summary>
/// Builds SshConfigSettings from transport config for native config resolution.
/// Handles ProxyJump, Include, and other advanced SSH config directives via Tmds.Ssh.
/// When a PasswordProvider is available, wires it as both the SSH password prompt
/// and (via pre-analysis) the key passphrase prompt.
/// </summary>
internal static class SshSettingsBuilder
{
    internal const string TestConfigEnvironmentVariable = "BEAGLETERM_SSH_CONFIG";
    internal const string TestKnownHostsEnvironmentVariable = "BEAGLETERM_SSH_KNOWN_HOSTS";

    /// <summary>
    /// Builds SshConfigSettings with optional credential overrides.
    /// </summary>
    public static SshConfigSettings Build(SshTransportConfig config,
        Func<string, Task<string>>? passwordProvider)
    {
        var display = config.Username != null
            ? $"{config.Username}@{config.Hostname}"
            : config.Hostname;

        return BuildCore(config.AuthMethod, config.IdentityFiles, passwordProvider, display);
    }

    /// <summary>
    /// Builds SshConfigSettings for workspace connections.
    /// </summary>
    public static SshConfigSettings Build(WorkspaceTransportConfig config,
        Func<string, Task<string>>? passwordProvider)
    {
        var display = config.Username != null
            ? $"{config.Username}@{config.Hostname}"
            : config.Hostname;

        return BuildCore(config.AuthMethod, config.IdentityFiles, passwordProvider, display);
    }

    public static Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        SshTransportConfig config,
        Func<string, Task<string>>? passwordProvider)
    {
        var display = config.Username != null
            ? $"{config.Username}@{config.Hostname}"
            : config.Hostname;

        return BuildExplicitClientSettingsIfNeededAsync(
            config.AuthMethod,
            config.IdentityFiles,
            passwordProvider,
            config.Hostname,
            config.Port,
            config.Username,
            display);
    }

    public static Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        WorkspaceTransportConfig config,
        Func<string, Task<string>>? passwordProvider,
        CancellationToken ct = default)
    {
        var display = config.Username != null
            ? $"{config.Username}@{config.Hostname}"
            : config.Hostname;

        return BuildExplicitClientSettingsIfNeededAsync(
            config.AuthMethod,
            config.IdentityFiles,
            passwordProvider,
            config.Hostname,
            config.Port,
            config.Username,
            display,
            ct);
    }

    private static async Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        SshAuthMethod authMethod,
        IReadOnlyList<string>? identityFiles,
        Func<string, Task<string>>? passwordProvider,
        string hostname,
        int port,
        string? username,
        string display,
        CancellationToken ct = default)
    {
        if (passwordProvider is null || identityFiles is not { Count: > 0 })
            return null;

        var encryptedKeys = SshKeyAnalyzer.FindEncryptedKeys(identityFiles);
        if (encryptedKeys.Count == 0)
            return null;

        var credentials = new List<Credential>();
        foreach (var path in identityFiles)
        {
            if (!File.Exists(path)) continue;

            if (encryptedKeys.Contains(path))
            {
                var passphrase = await passwordProvider($"Passphrase for {path}:")
                    .WaitAsync(ct).ConfigureAwait(false);
                credentials.Add(new PrivateKeyCredential(path, passphrase));
            }
            else
            {
                credentials.Add(new PrivateKeyCredential(path));
            }
        }

        if (authMethod == SshAuthMethod.Password)
        {
            var password = await passwordProvider($"Password for {display}:")
                .WaitAsync(ct).ConfigureAwait(false);
            credentials.Add(new PasswordCredential(password));
        }

        var settings = new SshClientSettings
        {
            AutoConnect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            HostName = hostname,
            Port = port,
            UserName = username ?? Environment.UserName,
            Credentials = credentials,
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            KeepAliveCountMax = 3,
            // OpenSSH accept-new (TOFU): trust first-seen host keys, refuse changed ones.
            HostAuthentication = SshHostKeyPolicy.AcceptNew,
            UpdateKnownHostsFileAfterAuthentication = true
        };
        ApplyIsolatedKnownHosts(settings);
        return settings;
    }

    private static SshConfigSettings BuildCore(SshAuthMethod authMethod,
        IReadOnlyList<string>? identityFiles,
        Func<string, Task<string>>? passwordProvider,
        string display)
    {
        var settings = new SshConfigSettings
        {
            AutoConnect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            // OpenSSH accept-new (TOFU): trust first-seen host keys, refuse changed ones.
            // StrictHostKeyChecking=accept-new (set in ApplyOptions) drives known_hosts recording
            // for the config path; this delegate guarantees the refuse-on-change property regardless.
            HostAuthentication = SshHostKeyPolicy.AcceptNew
        };

        ApplyIsolatedConfig(settings);

        ApplyOptions(settings, authMethod, identityFiles);

        // Wire the password provider as both SSH password prompt and key passphrase source.
        // SshConfigSettings.PasswordPrompt is called by Tmds.Ssh for:
        // - SSH password authentication
        // - Key passphrase prompting (when resolving encrypted keys from config)
        if (passwordProvider is not null)
        {
            settings.PasswordPrompt = async (ctx, ct) =>
                await passwordProvider($"Password for {display}:");
        }

        return settings;
    }

    private static void ApplyOptions(SshConfigSettings settings, SshAuthMethod authMethod,
        IReadOnlyList<string>? identityFiles)
    {
        var options = new Dictionary<SshConfigOption, SshConfigOptionValue>();

        // KeepAliveInterval and KeepAliveCountMax for stale connection detection
        options[SshConfigOption.ServerAliveInterval] = "15";
        options[SshConfigOption.ServerAliveCountMax] = "3";
        // OpenSSH accept-new: record first-seen host keys, refuse changed keys. (Was "no",
        // which silently accepted ANY key — including an attacker's — on every connect.)
        options[SshConfigOption.StrictHostKeyChecking] = "accept-new";

        var knownHosts = Environment.GetEnvironmentVariable(TestKnownHostsEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(knownHosts))
        {
            options[SshConfigOption.UserKnownHostsFile] = Path.GetFullPath(knownHosts);
            options[SshConfigOption.GlobalKnownHostsFile] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        }

        // Apply explicit identity files as config overrides
        if (identityFiles is { Count: > 0 })
        {
            options[SshConfigOption.IdentityFile] = new SshConfigOptionValue(identityFiles);
        }

        // For KeyFile-only auth, disable password
        if (authMethod == SshAuthMethod.KeyFile)
        {
            options[SshConfigOption.PasswordAuthentication] = "no";
        }

        settings.Options = options;
    }

    private static void ApplyIsolatedConfig(SshConfigSettings settings)
    {
        var configPath = Environment.GetEnvironmentVariable(TestConfigEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configPath)) return;

        settings.ConfigFilePaths = [Path.GetFullPath(configPath)];
    }

    internal static void ApplyIsolatedKnownHosts(SshClientSettings settings)
    {
        var knownHosts = Environment.GetEnvironmentVariable(TestKnownHostsEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(knownHosts)) return;

        settings.UserKnownHostsFilePaths = [Path.GetFullPath(knownHosts)];
        settings.GlobalKnownHostsFilePaths = [];
    }
}

/// <summary>
/// Builds the SSH destination string (user@host:port) from transport config.
/// </summary>
internal static class SshDestinationBuilder
{
    public static string Build(SshTransportConfig config)
    {
        var username = config.Username ?? Environment.UserName;
        return $"{username}@{config.Hostname}:{config.Port}";
    }

    public static string Build(WorkspaceTransportConfig config)
    {
        var username = config.Username ?? Environment.UserName;
        return $"{username}@{config.Hostname}:{config.Port}";
    }
}
