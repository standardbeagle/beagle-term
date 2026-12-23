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
    /// Prefer <see cref="CancellablePasswordProvider"/>: this shape carries no token, so when the
    /// prompt budget expires the transport can only stop WAITING for the answer — it cannot take
    /// the dialog down. See <see cref="CredentialPrompter"/>.
    /// </summary>
    public Func<string, Task<string>>? PasswordProvider { get; set; }

    /// <summary>
    /// Token-aware form of <see cref="PasswordProvider"/>; preferred when both are set. The token
    /// fires when the prompt budget (<see cref="CredentialPromptTimeoutMs"/>) expires or the
    /// connect is cancelled, so the implementer can dismiss the dialog instead of leaving it on
    /// screen collecting an answer that has nowhere to go. The GUI's
    /// <c>CredentialPromptService.PromptAsync(prompt, ct)</c> already has this shape.
    /// </summary>
    public Func<string, CancellationToken, Task<string>>? CancellablePasswordProvider { get; set; }

    /// <summary>
    /// Test seam: replaces the real <c>SshClient.ConnectAsync</c> with a task that runs under the
    /// same machine-deadline token. Unit tests of the deadline and prompt semantics must not
    /// reach the network � a DNS lookup for an unresolvable host is not reliably fast, and a
    /// connect that outlives the test kept the test host alive. Production never sets this.
    /// </summary>
    internal Func<CancellationToken, Task>? ConnectOverride { get; set; }

    /// <summary>
    /// Process-wide provider a freshly built transport starts with, assigned once by the GUI
    /// (<c>MessageRouter.RegisterCredentialHandlers</c>).
    ///
    /// <para>
    /// A bare <c>ssh://</c> PTY is built by <see cref="TransportFactory"/> with no connection
    /// manager behind it, so nothing was in a position to hand it the GUI's dialog the way
    /// <c>WorkspaceConnectionManager.Default</c> does for <c>workspace://</c>. Password and
    /// encrypted-key auth therefore failed on that path with no prompt ever shown. A static is
    /// the honest shape for a single-GUI desktop process: the dialog belongs to the window, not
    /// to a connection. An explicit per-instance assignment still wins.
    /// </para>
    /// <para>
    /// A factory, not a provider: each transport gets one that names ITS host on every question
    /// (<see cref="CredentialHost"/>), so the page can say which host is asking.
    /// </para>
    /// </summary>
    internal static Func<CredentialHost, Func<string, CancellationToken, Task<string>>>? DefaultPasswordProviderFor { get; set; }

    public SshPtyTransport(SshTransportConfig config)
    {
        _config = config;
        CancellablePasswordProvider = DefaultPasswordProviderFor?.Invoke(CredentialHost.Of(config));
    }

    public int Pid => -1; // Remote PID not available through SSH channel
    private Stream? _readerStream;

    /// <summary>The exit is only asked for once the output has ended.</summary>
    public bool OutputEndsWithProgram => true;

    public Stream ReaderStream => _readerStream
        ?? throw new InvalidOperationException("Transport not started");
    public Stream WriterStream => _process?.StandardInputStream
        ?? throw new InvalidOperationException("Transport not started");
    public string TransportKind => "ssh";
    public string Host => _config.Username != null ? $"{_config.Username}@{_config.Hostname}" : _config.Hostname;

    public event EventHandler<int>? ProcessExited;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <summary>
    /// MACHINE budget for TCP connect + SSH handshake + key auth — the same figure the
    /// workspace:// path applies to its ssh:connect stage
    /// (<see cref="WorkspaceConnection.SshAuthTimeoutMs"/>). It is suspended while a credential
    /// prompt is on screen; the person answering is bounded by
    /// <see cref="CredentialPromptTimeoutMs"/> instead. Settable so tests can drive the deadline
    /// without waiting the full budget.
    /// </summary>
    internal int AuthTimeoutMs { get; set; } = WorkspaceConnection.SshAuthTimeoutMs;

    /// <summary>
    /// Budget for a PERSON to answer the password / passphrase dialog. See
    /// <see cref="CredentialPrompter.DefaultPromptTimeoutMs"/> for why it is minutes, not seconds,
    /// and why it is not the same number as <see cref="AuthTimeoutMs"/>. Settable for tests.
    /// </summary>
    internal int CredentialPromptTimeoutMs { get; set; } = CredentialPrompter.DefaultPromptTimeoutMs;

    /// <summary>
    /// Budget for the TCP connect alone (<see cref="WorkspaceConnection.SshTcpConnectTimeoutMs"/>),
    /// inside <see cref="AuthTimeoutMs"/>. Settable for tests.
    /// </summary>
    internal int TcpConnectTimeoutMs { get; set; } = WorkspaceConnection.ResolveTcpConnectTimeoutMs();

    public async Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
    {
        var destination = SshDestinationBuilder.Build(_config);

        // Two clocks. The machine clock (AuthTimeoutMs) bounds TCP + handshake + key auth and is
        // SUSPENDED while a credential prompt is up; the prompt clock (CredentialPromptTimeoutMs)
        // bounds the person. Before this the two shared one 15s budget: the prompt used to be
        // unbounded (a dismissed-but-not-cancelled dialog left the PTY pending forever), and the
        // fix for that bounded it with the machine figure — so a password typed at second 16 was
        // abandoned while the dialog stayed on screen.
        using var machine = new ConnectDeadline(TimeSpan.FromMilliseconds(AuthTimeoutMs));
        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct, machine.Token);
        var prompter = CredentialPrompter.Create(
            PasswordProvider, CancellablePasswordProvider, CredentialPromptTimeoutMs, machine);
        // The TCP connect's own shorter clock, as on the workspace:// path — an unanswered SYN is
        // "host not responding" in seconds, not the whole machine budget.
        using var tcpWatch = new SshTcpConnectWatch(TimeSpan.FromMilliseconds(TcpConnectTimeoutMs));
        try
        {
            var explicitSettings = await SshSettingsBuilder
                .BuildExplicitClientSettingsIfNeededAsync(_config, prompter, authCts.Token)
                .ConfigureAwait(false);
            if (ConnectOverride is not null)
            {
                await ConnectOverride(authCts.Token).ConfigureAwait(false);
                throw new InvalidOperationException("ConnectOverride completed; it exists only to exercise the failure paths");
            }
            _client = explicitSettings is not null
                ? new SshClient(explicitSettings, tcpWatch)
                : new SshClient(destination, SshSettingsBuilder.Build(_config, prompter), tcpWatch);
            await WorkspaceConnection.ConnectWithinTcpBudgetAsync(
                _client.ConnectAsync, tcpWatch, $"{_config.Hostname}:{_config.Port}", Host, authCts.Token);
        }
        catch (CredentialPromptTimeoutException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"SSH credential prompt for {Host} was not answered within {CredentialPromptTimeoutMs / 1000}s", ex);
        }
        catch (ConnectionFailedException ex) when (ex.Reason == ConnectionFailureReason.HostUnreachable)
        {
            // Same exception shape the machine budget below has always produced for this PTY.
            throw new TimeoutException(
                $"SSH host {Host} is not responding: no answer to the TCP connect within " +
                $"{TcpConnectTimeoutMs / 1000.0:0.#}s (host unreachable)", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && machine.IsExpired)
        {
            throw new TimeoutException(
                $"SSH authentication to {Host} did not complete within {AuthTimeoutMs / 1000}s " +
                "(host unreachable or handshake stalled)");
        }

        // Open an interactive shell with PTY
        var execOptions = new ExecuteOptions
        {
            AllocateTerminal = true,
            TerminalType = "xterm-256color",
            TerminalSize = new TerminalSize(options.Cols, options.Rows)
        };

        _process = await _client.ExecuteShellAsync(execOptions, ct);
        // Detect exit via stdout EOF rather than a concurrent MonitorExitAsync: calling
        // GetExitStatusAsync *while a read is in flight* sets _skippingStdout and breaks
        // SshProcessStream reads (Tmds.Ssh). The OnStdoutEof callback fires only after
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
            _process?.SetTerminalSize(new TerminalSize(cols, rows));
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
/// Thrown by <see cref="CredentialPrompter"/> when a person did not answer a credential prompt
/// within its budget. A <see cref="TimeoutException"/> so existing timeout handling still
/// recognises it; a distinct type so the connect path can tell "nobody answered" from "the host
/// did not answer" — the two used to share one message.
/// </summary>
internal sealed class CredentialPromptTimeoutException : TimeoutException
{
    public CredentialPromptTimeoutException(string prompt, int budgetMs)
        : base($"Credential prompt '{prompt}' was not answered within {budgetMs / 1000}s")
    {
    }
}

/// <summary>
/// Runs an interactive credential prompt under a HUMAN budget, and suspends the machine deadline
/// the prompt would otherwise be counted against while it is on screen.
/// </summary>
/// <remarks>
/// <para>
/// One of these is built per connect from whichever provider the caller supplied and is handed to
/// <see cref="SshSettingsBuilder"/>, which uses it for every prompt Tmds.Ssh or the key
/// pre-analysis raises: passphrases for encrypted identity files, the explicit password, the
/// ssh-config-path password prompt. Every prompt therefore gets the same budget and the same
/// clock-stopping behaviour, and none of them is timed as if it were a TCP handshake.
/// </para>
/// <para>
/// The legacy <c>Func&lt;string, Task&lt;string&gt;&gt;</c> provider has no token to hand the
/// dialog. Adapted through <see cref="Create"/>, an expired budget stops WAITING for its answer
/// (<see cref="Task.WaitAsync(CancellationToken)"/>) but cannot dismiss the dialog. That is
/// tolerable only because the GUI dialog auto-cancels itself at 60s
/// (<c>CredentialPromptService.PromptAsync</c>, <c>AuthDialog.svelte</c>) — shorter than
/// <see cref="DefaultPromptTimeoutMs"/>, so the dialog always comes down before this budget fires.
/// A provider set through the token-aware shape is dismissed by the token itself, which is the
/// shape the GUI wires (<c>CredentialPromptService.CreateCancellablePasswordProvider</c>).
/// </para>
/// </remarks>
internal sealed class CredentialPrompter
{
    /// <summary>
    /// How long a PERSON gets to answer a password or passphrase dialog. This bounds a human, not
    /// a machine: it has to cover looking a password up in a manager, reaching for a hardware
    /// token, being briefly away from the desk. Three minutes. It is deliberately not the 15s
    /// machine figure that bounds the handshake — applying that to a person is what made a
    /// password typed at second 16 go nowhere — and it is longer than the GUI dialog's own 60s
    /// auto-cancel, so an orphaned dialog cannot outlive this budget.
    /// </summary>
    internal const int DefaultPromptTimeoutMs = 180_000;

    private readonly Func<string, CancellationToken, Task<string>> _provider;
    private readonly int _promptTimeoutMs;

    /// <summary>
    /// EVERY machine clock the prompt is nested inside, innermost first. There is more than one:
    /// the workspace path runs a per-stage <c>ssh:connect</c> budget inside the manager's whole
    /// connect budget (120s SSH / 180s WSL), and suspending only the stage left the outer one
    /// running — so answering the dialog after ~115s failed the connect on the manager's deadline
    /// while the dialog was still on screen, and the advertised 180s prompt budget was
    /// unreachable. A clock that is not suspended is a clock that can kill the answer.
    /// </summary>
    private readonly IReadOnlyList<ConnectDeadline> _machineDeadlines;

    internal CredentialPrompter(
        Func<string, CancellationToken, Task<string>> provider,
        int promptTimeoutMs,
        ConnectDeadline? machineDeadline,
        ConnectDeadline? outerDeadline = null)
    {
        _provider = provider;
        _promptTimeoutMs = promptTimeoutMs;
        _machineDeadlines = new[] { machineDeadline, outerDeadline }
            .Where(d => d is not null)
            .Select(d => d!)
            .Distinct()
            .ToArray();
    }

    /// <summary>The per-prompt budget for the person.</summary>
    internal TimeSpan PromptTimeout => TimeSpan.FromMilliseconds(_promptTimeoutMs);

    /// <summary>
    /// The provider that can also offer "Remember this password" and say whether it was ticked
    /// (<see cref="CredentialPromptService.CreateQuestionProvider"/>). Null: a plain prompt, nothing
    /// offered, and <see cref="AskAsync"/> answers with Remember false.
    /// </summary>
    internal Func<CredentialQuestion, CancellationToken, Task<CredentialAnswer>>? QuestionProvider { get; set; }

    /// <summary>This connect's remembered login password, when one can be kept (<see cref="SshLoginPasswords"/>).</summary>
    internal SshLoginPasswordSession? LoginPasswords { get; set; }

    /// <summary>
    /// Nobody to ask (the Connection Doctor's login): a remembered password is offered, and a login
    /// it does not open fails as it would with no prompter, never with a question.
    /// </summary>
    internal bool RecallOnly { get; init; }

    /// <summary>A prompter that only offers the password remembered for this login; null when none can be.</summary>
    internal static CredentialPrompter? RecallOnlyFor(string? connectionKey) =>
        SshLoginPasswords.SessionFor(connectionKey) is { } memory
            ? new CredentialPrompter((_, _) => Task.FromResult<string>(null!), DefaultPromptTimeoutMs, null, null)
            {
                RecallOnly = true,
                LoginPasswords = memory,
            }
            : null;

    /// <summary>
    /// <see cref="PromptAsync"/> for a question that may offer to remember its answer: the same
    /// budget, the same suspended machine clocks.
    /// </summary>
    internal async Task<CredentialAnswer> AskAsync(CredentialQuestion question, CancellationToken machineCt)
    {
        if (QuestionProvider is not { } ask || !question.OfferRemember)
            return new CredentialAnswer(await PromptAsync(question.Prompt, machineCt).ConfigureAwait(false), false);

        var suspensions = new List<IDisposable>(_machineDeadlines.Count);
        foreach (var deadline in _machineDeadlines)
            suspensions.Add(deadline.Suspend());
        try
        {
            using var promptCts = CancellationTokenSource.CreateLinkedTokenSource(machineCt);
            promptCts.CancelAfter(_promptTimeoutMs);
            try
            {
                return await ask(question, promptCts.Token).WaitAsync(promptCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (promptCts.IsCancellationRequested
                                                     && !machineCt.IsCancellationRequested)
            {
                throw new CredentialPromptTimeoutException(question.Prompt, _promptTimeoutMs);
            }
        }
        finally
        {
            for (var i = suspensions.Count - 1; i >= 0; i--)
                suspensions[i].Dispose();
        }
    }

    /// <summary>
    /// Builds a prompter from whichever provider shape the caller set — the token-aware one wins
    /// when both are present — or null when there is no provider at all (key-only auth).
    /// </summary>
    /// <param name="outerDeadline">
    /// The enclosing connect budget, when the prompt runs inside one (the manager's 120s/180s
    /// deadline). Suspended alongside <paramref name="machineDeadline"/>.
    /// </param>
    internal static CredentialPrompter? Create(
        Func<string, Task<string>>? legacyProvider,
        Func<string, CancellationToken, Task<string>>? cancellableProvider,
        int promptTimeoutMs,
        ConnectDeadline? machineDeadline,
        ConnectDeadline? outerDeadline = null)
    {
        if (cancellableProvider is not null)
            return new CredentialPrompter(cancellableProvider, promptTimeoutMs, machineDeadline, outerDeadline);
        if (legacyProvider is null)
            return null;
        return new CredentialPrompter(
            (prompt, ct) => legacyProvider(prompt).WaitAsync(ct), promptTimeoutMs, machineDeadline,
            outerDeadline);
    }

    /// <summary>Adapts a legacy provider with the default budget and no machine clock to stop.</summary>
    internal static CredentialPrompter? FromLegacy(Func<string, Task<string>>? legacyProvider)
        => Create(legacyProvider, null, DefaultPromptTimeoutMs, machineDeadline: null);

    /// <summary>
    /// Asks the person. <paramref name="machineCt"/> is the token of the machine-side operation
    /// the prompt interrupts (the connect); it still cancels the prompt, but its DEADLINE is
    /// suspended for the duration. Throws <see cref="CredentialPromptTimeoutException"/> when the
    /// prompt budget expires first; a provider's own cancellation propagates unchanged.
    /// </summary>
    internal async Task<string> PromptAsync(string prompt, CancellationToken machineCt)
    {
        var suspensions = new List<IDisposable>(_machineDeadlines.Count);
        foreach (var deadline in _machineDeadlines)
            suspensions.Add(deadline.Suspend());

        try
        {
            return await PromptCoreAsync(prompt, machineCt).ConfigureAwait(false);
        }
        finally
        {
            for (var i = suspensions.Count - 1; i >= 0; i--)
                suspensions[i].Dispose();
        }
    }

    private async Task<string> PromptCoreAsync(string prompt, CancellationToken machineCt)
    {
        using var promptCts = CancellationTokenSource.CreateLinkedTokenSource(machineCt);
        promptCts.CancelAfter(_promptTimeoutMs);
        try
        {
            // WaitAsync: the budget is enforced HERE, not delegated to the provider. A provider
            // that ignores its token (the legacy adapter cannot observe one at all) would
            // otherwise hold the connect open for as long as the dialog stays unanswered.
            return await _provider(prompt, promptCts.Token).WaitAsync(promptCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (promptCts.IsCancellationRequested
                                                 && !machineCt.IsCancellationRequested)
        {
            throw new CredentialPromptTimeoutException(prompt, _promptTimeoutMs);
        }
    }
}

/// <summary>
/// Builds SshConfigSettings from transport config for native config resolution.
/// Handles ProxyJump, Include, and other advanced SSH config directives via Tmds.Ssh.
/// When a <see cref="CredentialPrompter"/> is available, wires it as both the SSH password
/// prompt and (via pre-analysis) the key passphrase prompt.
/// </summary>
internal static class SshSettingsBuilder
{
    internal const string TestConfigEnvironmentVariable = "BEAGLETERM_SSH_CONFIG";
    internal const string TestKnownHostsEnvironmentVariable = "BEAGLETERM_SSH_KNOWN_HOSTS";

    /// <summary>
    /// Tmds.Ssh's own connect ceiling for TCP + handshake + auth. Our deadlines are the real
    /// bound; this is the library's backstop and matches its default.
    /// </summary>
    private static readonly TimeSpan TmdsConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Builds SshConfigSettings with optional credential overrides.
    /// </summary>
    public static SshConfigSettings Build(SshTransportConfig config, CredentialPrompter? prompter)
    {
        var display = config.Username != null
            ? $"{config.Username}@{config.Hostname}"
            : config.Hostname;

        return BuildCore(config.AuthMethod, config.IdentityFiles, prompter, display,
            new SshConfigPreprocessor.MatchContext(config.Hostname, config.Username, config.Port, Environment.UserName));
    }

    /// <summary>
    /// Builds SshConfigSettings for workspace connections.
    /// </summary>
    public static SshConfigSettings Build(WorkspaceTransportConfig config, CredentialPrompter? prompter,
        HostKeyGate? hostKeyGate = null)
    {
        var display = config.Username != null
            ? $"{config.Username}@{config.Hostname}"
            : config.Hostname;

        // Matched against the alias the user named, when there was one: OpenSSH evaluates
        // `Match originalhost` and `%h` against the host as given, before HostName applies.
        var settings = BuildCore(config.AuthMethod, config.IdentityFiles, prompter, display,
            new SshConfigPreprocessor.MatchContext(config.HostAlias ?? config.Hostname, config.Username, config.Port, Environment.UserName,
                DecideOriginalHost: config.HostAlias is not null),
            config.ProxyJump);
        ApplyHostKeyGate(settings, hostKeyGate ?? HostKeyGateFor(config));
        return settings;
    }

    /// <summary>The gate a workspace connect decides its host key with (<see cref="HostKeyGate"/>).</summary>
    public static HostKeyGate HostKeyGateFor(WorkspaceTransportConfig config)
        => new(config.Hostname, config.Port, config.AskBeforeTrustingNewHostKey);

    /// <summary>
    /// A host typed by hand is asked about: the config path calls the settings' delegate for an
    /// unknown key only in ask mode (under <c>accept-new</c> Tmds.Ssh accepts it itself), and
    /// records the key after the login as it does for accept-new. A changed key is refused by the
    /// library before the delegate is reached, in both modes.
    /// <para>
    /// Ask mode is Tmds.Ssh's default when nothing sets <c>StrictHostKeyChecking</c>, and the only
    /// way to get it: the option parser takes <c>no</c>, <c>accept-new</c> and <c>yes</c> and throws
    /// on <c>ask</c> (measured: every connect to a typed host failed with "Unsupported value
    /// 'ask'"). So the accept-new option is removed rather than replaced. A user's own
    /// <c>Host *</c> setting for it still applies, as it would to <c>ssh</c>.
    /// </para>
    /// </summary>
    internal static void ApplyHostKeyGate(SshConfigSettings settings, HostKeyGate gate)
    {
        if (!gate.AskOnUnknown) return;
        settings.Options?.Remove(SshConfigOption.StrictHostKeyChecking);
        settings.HostAuthentication = gate.Decide;
    }

    /// <summary>
    /// The SSH client a workspace (session-server) connection uses: the ONE place it is built.
    /// Keys that need a passphrase go through explicit settings (asked up front through
    /// <paramref name="prompter"/>); everything else through <c>~/.ssh/config</c> as
    /// <see cref="SshConfigPreprocessor"/> prepares it — HostName, Port, User, ProxyJump,
    /// <c>Match exec</c>. Not connected; the caller connects on its own budget.
    ///
    /// <para>The connection doctor used to build its own <c>user@host:port</c> settings and
    /// ignore the config entirely, so for any host whose route lives in the config (an alias, a
    /// jump host, a non-default port) it probed a different machine — or none — than the connect
    /// it was diagnosing.</para>
    /// </summary>
    public static async Task<SshClient> CreateClientAsync(
        WorkspaceTransportConfig config, CredentialPrompter? prompter, CancellationToken ct,
        SshTcpConnectWatch? tcpWatch = null, HostKeyGate? hostKeyGate = null)
    {
        var gate = hostKeyGate ?? HostKeyGateFor(config);
        var explicitSettings = await BuildExplicitClientSettingsIfNeededAsync(config, prompter, ct)
            .ConfigureAwait(false);
        if (explicitSettings is not null)
        {
            // Called for unknown AND changed keys on this path; the gate accepts only a first-seen
            // key it may (trust-on-first-use, or the person's Trust), and remembers what it refused.
            explicitSettings.HostAuthentication = gate.Decide;
            return new SshClient(explicitSettings, tcpWatch);
        }

        return new SshClient(SshDestinationBuilder.Build(config), Build(config, prompter, gate), tcpWatch);
    }

    /// <summary>Legacy-provider adapter; see <see cref="CredentialPrompter.FromLegacy"/>.</summary>
    public static Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        SshTransportConfig config,
        Func<string, Task<string>>? passwordProvider,
        CancellationToken ct = default)
        => BuildExplicitClientSettingsIfNeededAsync(config, CredentialPrompter.FromLegacy(passwordProvider), ct);

    /// <summary>Legacy-provider adapter; see <see cref="CredentialPrompter.FromLegacy"/>.</summary>
    public static Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        WorkspaceTransportConfig config,
        Func<string, Task<string>>? passwordProvider,
        CancellationToken ct = default)
        => BuildExplicitClientSettingsIfNeededAsync(config, CredentialPrompter.FromLegacy(passwordProvider), ct);

    public static Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        SshTransportConfig config,
        CredentialPrompter? prompter,
        CancellationToken ct = default)
    {
        return BuildExplicitClientSettingsIfNeededAsync(
            config.AuthMethod,
            config.IdentityFiles,
            prompter,
            config.Hostname,
            config.Port,
            config.Username,
            ct);
    }

    public static Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        WorkspaceTransportConfig config,
        CredentialPrompter? prompter,
        CancellationToken ct = default)
    {
        // Explicit settings read no config, so they cannot route through a jump host: take the
        // config path, whose prompter also serves a key's passphrase.
        if (!string.IsNullOrWhiteSpace(config.ProxyJump))
            return Task.FromResult<SshClientSettings?>(null);

        return BuildExplicitClientSettingsIfNeededAsync(
            config.AuthMethod,
            config.IdentityFiles,
            prompter,
            config.Hostname,
            config.Port,
            config.Username,
            ct);
    }

    private static async Task<SshClientSettings?> BuildExplicitClientSettingsIfNeededAsync(
        SshAuthMethod authMethod,
        IReadOnlyList<string>? identityFiles,
        CredentialPrompter? prompter,
        string hostname,
        int port,
        string? username,
        CancellationToken ct = default)
    {
        // A password-only policy offers no key, so it never needs a key's passphrase asked up
        // front: the config path (PubkeyAuthentication no, PasswordPrompt) serves it.
        if (prompter is null || authMethod == SshAuthMethod.Password || identityFiles is not { Count: > 0 })
            return null;

        var encryptedKeys = SshKeyAnalyzer.FindEncryptedKeys(identityFiles);
        if (encryptedKeys.Count == 0)
            return null;

        var credentials = new List<Credential>();
        foreach (var path in identityFiles)
        {
            if (!File.Exists(path)) continue;

            PrivateKeyCredential key;
            if (encryptedKeys.Contains(path))
            {
                var passphrase = await prompter.PromptAsync($"Passphrase for {path}:", ct)
                    .ConfigureAwait(false);
                key = new PrivateKeyCredential(path, passphrase);
            }
            else
            {
                key = new PrivateKeyCredential(path);
            }

            // A certificate beside the key (`id-cert.pub`, OpenSSH's naming) is offered first, as
            // OpenSSH does; the bare key stays as the fallback for a server that ignores the CA.
            if (CertificatePathFor(path) is { } certPath && File.Exists(certPath))
                credentials.Add(new CertificateCredential(certPath, key));
            credentials.Add(key);
        }

        // Naming a passphrase-protected key must not hide the agent's keys: the explicit list
        // replaces the library's defaults, which included the agent. (A password-only policy never
        // reaches here — it returned above — and is served by the config path's PasswordPrompt.)
        credentials.Add(new SshAgentCredentials());

        var settings = new SshClientSettings
        {
            AutoConnect = true,
            // Every prompt on this path has already been answered above, so the library's connect
            // ceiling bounds machine work only.
            ConnectTimeout = TmdsConnectTimeout,
            // Explicit settings read no config, so this path connects to the parse-time
            // resolution (TransportConfig.Parse: HostName and Port of the alias's Host blocks),
            // not the full evaluation the config path gets through SshDestinationBuilder.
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

    /// <summary>OpenSSH's certificate name for an identity file: <c>id_ed25519</c> -> <c>id_ed25519-cert.pub</c>.</summary>
    internal static string? CertificatePathFor(string identityPath)
        => string.IsNullOrWhiteSpace(identityPath) ? null : identityPath + "-cert.pub";

    private static SshConfigSettings BuildCore(SshAuthMethod authMethod,
        IReadOnlyList<string>? identityFiles,
        CredentialPrompter? prompter,
        string display,
        SshConfigPreprocessor.MatchContext matchContext,
        string? proxyJump = null)
    {
        var settings = new SshConfigSettings
        {
            AutoConnect = true,
            ConnectTimeout = TmdsConnectTimeout,
            // OpenSSH accept-new (TOFU): trust first-seen host keys, refuse changed ones.
            // StrictHostKeyChecking=accept-new (set in ApplyOptions) drives known_hosts recording
            // for the config path; this delegate guarantees the refuse-on-change property regardless.
            HostAuthentication = SshHostKeyPolicy.AcceptNew
        };

        ApplyConfigFiles(settings, matchContext);

        ApplyOptions(settings, authMethod, identityFiles);

        // The client is handed the alias's resolved HostName, so the alias's own Host block (and
        // the ProxyJump in it) never applies; without this the target is contacted directly,
        // bypassing the bastion the config requires.
        if (ResolveProxyJump(proxyJump) is { } jump)
            settings.Options![SshConfigOption.ProxyJump] = jump;

        // Wire the prompter as both SSH password prompt and key passphrase source.
        // SshConfigSettings.PasswordPrompt is called by Tmds.Ssh for:
        // - SSH password authentication
        // - Key passphrase prompting (when resolving encrypted keys from config)
        if (prompter is not null)
        {
            // Tmds.Ssh's token is linked to the caller's ConnectAsync token, so a cancelled connect
            // still cancels the prompt. The prompter suspends the caller's machine deadline for
            // the duration and applies the human budget instead.
            // A remembered password (SshLoginPasswords) answers the FIRST attempt without a dialog.
            // A second call means the server refused what was just sent, so the person is asked,
            // told when it was the saved password that was refused, and offered to remember the
            // new one. The saved one is never deleted here: a refused password is not proof it is
            // wrong forever, and the person replaces it by ticking Remember on the new one.
            var memory = prompter.LoginPasswords;
            settings.PasswordPrompt = async (ctx, ct) =>
            {
                if (memory is not null && ctx.Attempt == 1
                    && await memory.RecallAsync(ct).ConfigureAwait(false) is { } saved)
                    return saved;
                if (prompter.RecallOnly)
                    return null; // Tmds: Skipped on the first attempt, Failure after it.
                var answer = await prompter.AskAsync(new CredentialQuestion(
                    SshLoginPasswords.PromptFor(display, memory?.SavedPasswordTried == true),
                    OfferRemember: memory is not null), ct).ConfigureAwait(false);
                memory?.Answered(answer);
                return answer.Value;
            };

            // On this path the prompt runs INSIDE Tmds.Ssh's ConnectAsync, under the library's own
            // connect ceiling — which would cut the person off at 15s exactly as our machine
            // budget used to. Lift the ceiling to machine + person. It remains a backstop: the
            // machine work is bounded by the caller's suspended deadline, the person by the
            // prompter.
            settings.ConnectTimeout = TmdsConnectTimeout + prompter.PromptTimeout;
        }

        return settings;
    }

    /// <summary>
    /// Expands each hop of a <c>ProxyJump</c> list (<c>[user@]host[:port]</c>, where host may be an
    /// alias) to a literal <c>user@hostname:port</c>. Tmds.Ssh takes the option value as a literal
    /// destination and does not look an alias up, so <c>ProxyJump bastion</c> failed with "no such
    /// host". Null for no jump (<c>none</c> or empty).
    /// </summary>
    internal static string? ResolveProxyJump(string? spec, string? configPath = null)
    {
        if (string.IsNullOrWhiteSpace(spec) || spec.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;

        configPath ??= ConfigFilePaths().FirstOrDefault(File.Exists);
        var hops = new List<string>();
        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var hop = raw;
            string? user = null;
            var at = hop.LastIndexOf('@');
            if (at >= 0) { user = hop[..at]; hop = hop[(at + 1)..]; }

            int? port = null;
            var colon = hop.LastIndexOf(':');
            if (colon >= 0 && !hop.Contains('[') && hop.IndexOf(':') == colon
                && int.TryParse(hop[(colon + 1)..], out var p))
            {
                port = p;
                hop = hop[..colon];
            }

            var resolved = configPath is null ? null : SshConfigReader.Resolve(hop, configPath);
            var host = resolved?.HostName ?? hop;
            user ??= resolved?.User;
            port ??= resolved?.Port;
            hops.Add($"{(user is null ? "" : user + "@")}{host}{(port is { } q ? ":" + q : "")}");
        }
        return hops.Count == 0 ? null : string.Join(',', hops);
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
        // Tmds.Ssh 0.19 ignored both directives; since 0.25 a `Host *` block with ForwardAgent or
        // ForwardX11 turns them on for every command run here, the session daemon's launch included.
        // The daemon outlives the connection, so its terminals would inherit an SSH_AUTH_SOCK (or
        // DISPLAY) that dies with it, and the host would hold the user's agent unasked. Stay off.
        options[SshConfigOption.ForwardAgent] = "no";
        options[SshConfigOption.ForwardX11] = "no";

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
        else if (Environment.GetEnvironmentVariable(SshLoginKey.TestKeyEnvironmentVariable) is { Length: > 0 })
        {
            // Test only: the isolated stand-in for ~/.ssh/id_ed25519 (SshLoginKey), so a login that
            // names no key offers the one "Set up key login" made, as the real default path would.
            options[SshConfigOption.IdentityFile] = new SshConfigOptionValue(new[] { SshLoginKey.PrivateKeyPath });
        }

        // The profile's policy is a policy, not a hint: each method rules the others out, the way
        // `ssh -o` options override the config. Agent (the default) leaves the config's own
        // choices alone.
        switch (authMethod)
        {
            case SshAuthMethod.KeyFile:
                options[SshConfigOption.PasswordAuthentication] = "no";
                // Only the named key(s): an agent holding several other keys can exhaust the
                // server's MaxAuthTries before the one the profile names is ever offered — the
                // usual failure for a key kept outside the default search paths.
                if (identityFiles is { Count: > 0 })
                    options[SshConfigOption.IdentitiesOnly] = "yes";
                break;

            case SshAuthMethod.Password:
                // Password-only: no key from the agent, the config or the default paths is
                // offered first (each offer counts against MaxAuthTries, and a host that accepts
                // one of them would be logged into with a credential the profile did not choose).
                options[SshConfigOption.PubkeyAuthentication] = "no";
                options[SshConfigOption.PreferredAuthentications] = "password";
                break;
        }

        settings.Options = options;
    }

    /// <summary>
    /// The config files Tmds.Ssh reads: the isolated test config when one is set, else its
    /// defaults (the user's and the system's) — passed through <see cref="SshConfigPreprocessor"/>,
    /// which decides any <c>Match exec</c> Tmds.Ssh cannot evaluate and leaves every other config
    /// exactly as it was.
    /// </summary>
    private static void ApplyConfigFiles(SshConfigSettings settings, SshConfigPreprocessor.MatchContext matchContext)
    {
        var paths = ConfigFilePaths();
        var prepared = SshConfigPreprocessor.Prepare(paths, matchContext);
        settings.ConfigFilePaths = prepared.ToList();
    }

    /// <summary>
    /// The config files a connect reads, before any rewriting: the isolated test config when
    /// <see cref="TestConfigEnvironmentVariable"/> is set, else Tmds.Ssh's defaults.
    /// </summary>
    internal static IReadOnlyList<string> ConfigFilePaths()
    {
        var configPath = Environment.GetEnvironmentVariable(TestConfigEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configPath)
            ? SshConfigSettings.DefaultConfigFilePaths.ToList()
            : [Path.GetFullPath(configPath)];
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
/// The destination (<c>[user@]host[:port]</c>) the SSH client is asked to connect to, beside the
/// <c>~/.ssh/config</c> files <see cref="SshSettingsBuilder"/> hands it. This is where the
/// connect's port is decided — for the session-server connect, the raw PTY transport and the
/// connection doctor alike.
///
/// <para>
/// OpenSSH's order: a port that was named — in the URI, or by the alias's <c>Host</c> block as
/// <see cref="TransportConfig.Parse(string?)"/> read it — is given, and wins (as <c>ssh -p</c>
/// does). A port nothing named (<see cref="WorkspaceTransportConfig.PortIsDefaulted"/>) is left
/// out, so the client takes it from its own evaluation of the config — <c>Match</c> (with
/// <c>exec</c> decided by <see cref="SshConfigPreprocessor"/>), <c>Include</c> — else 22.
/// </para>
/// <para>
/// It used to give <c>{Port}</c> always, and a URI that named no port parsed to 22 whenever the
/// one-file parse found no Port: so a Port in an <c>Include</c>d file or a <c>Match</c> block was
/// overridden by 22 on every connect, though the client had read it.
/// </para>
/// <para>
/// The host stays <see cref="WorkspaceTransportConfig.Hostname"/> — the alias already resolved
/// through its HostName — so the client does not apply the alias's own <c>Host</c> block itself.
/// That is deliberate: Tmds.Ssh throws on directives it does not implement (<c>HostKeyAlias</c>,
/// <c>ProxyCommand</c>, <c>SetEnv</c>, <c>AddressFamily</c> …), and handing it the alias would make every such
/// block, the E2E fixture's included, fail to connect. What it needs from that block, the parse
/// already supplies (HostName, Port, User, IdentityFile).
/// </para>
/// </summary>
internal static class SshDestinationBuilder
{
    public static string Build(SshTransportConfig config)
        => Format(config.Username ?? Environment.UserName, config.Hostname, config.PortIsDefaulted ? null : config.Port);

    public static string Build(WorkspaceTransportConfig config)
        => Format(config.Username ?? Environment.UserName, config.Hostname, config.PortIsDefaulted ? null : config.Port);

    // An IPv6 literal is bracketed: Tmds.Ssh takes the LAST colon as the port separator, so a bare
    // "::1" with no port would read as host "::" port 1.
    private static string Format(string username, string host, int? port)
        => $"{username}@{(host.Contains(':') ? $"[{host}]" : host)}{(port is { } p ? $":{p}" : "")}";
}
