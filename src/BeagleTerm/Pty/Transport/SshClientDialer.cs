using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Signs in to one host over SSH with Tmds.Ssh, for whatever is then opened there: the clocks, the questions to the
/// person, the host-key decision, the jump host. Build the client, connect it; the caller owns the client, runs each step
/// under its own stage, and words the failure.
///
/// <para>
/// <see cref="MachineClock"/> bounds the machine's work and stops while a person answers a prompt
/// (<see cref="CredentialPrompter"/>). It runs from construction: a caller whose first step has another budget suspends it.
/// The TCP connect has a shorter clock of its own (<see cref="SshTcpConnectWatch"/>), which starts with the connect and never
/// contains a prompt, because every prompt comes after the socket is up.
/// </para>
/// </summary>
internal sealed class SshClientDialer : IDisposable
{
    private readonly SshEndpointConfig _config;
    private readonly SshTcpConnectWatch _tcpWatch;
    private CredentialPrompter? _prompter;

    public SshClientDialer(SshEndpointConfig config, int machineTimeoutMs, int tcpConnectTimeoutMs)
    {
        _config = config;
        MachineClock = new ConnectDeadline(TimeSpan.FromMilliseconds(machineTimeoutMs));
        _tcpWatch = new SshTcpConnectWatch(TimeSpan.FromMilliseconds(tcpConnectTimeoutMs));
        HostKeyGate = SshSettingsBuilder.HostKeyGateFor(config);
    }

    /// <summary>The budget for TCP, handshake and key auth. The caller links its token into the steps.</summary>
    public ConnectDeadline MachineClock { get; }

    /// <summary>The host-key decision of this sign-in; names a refused key.</summary>
    public HostKeyGate HostKeyGate { get; }

    /// <summary>
    /// Lets the sign-in ask the person. Not called: a key that needs a passphrase, or a host that wants a password, fails
    /// the login instead.
    /// </summary>
    /// <param name="questions">
    /// Set when the dialog can say whether "Remember this password" was ticked. Only then is a remembered login password
    /// (<see cref="SshLoginPasswords"/>) offered, and only then can one be kept (<see cref="KeepLoginPasswordAsync"/>).
    /// </param>
    /// <param name="outerDeadline">The budget this sign-in runs inside, stopped along with <see cref="MachineClock"/>.</param>
    public void AskThrough(
        Func<string, Task<string>>? legacyProvider,
        Func<string, CancellationToken, Task<string>>? provider,
        int promptTimeoutMs,
        Func<CredentialQuestion, CancellationToken, Task<CredentialAnswer>>? questions = null,
        ConnectDeadline? outerDeadline = null)
    {
        _prompter = CredentialPrompter.Create(legacyProvider, provider, promptTimeoutMs, MachineClock, outerDeadline);
        if (_prompter is null) return;
        _prompter.QuestionProvider = questions;
        _prompter.LoginPasswords = questions is not null ? SshLoginPasswords.SessionFor(_config.ConnectionKey) : null;
    }

    /// <summary>The client, not yet connected. Asks for the passphrase of a named key that has one.</summary>
    public Task<SshClient> CreateClientAsync(CancellationToken ct)
        => SshSettingsBuilder.CreateClientAsync(_config, _prompter, ct, _tcpWatch, HostKeyGate);

    /// <summary>Connects and signs in. A TCP connect nobody answers is <see cref="ConnectionFailureReason.HostUnreachable"/>.</summary>
    /// <param name="host">The host as the failure names it.</param>
    public Task ConnectAsync(SshClient client, string host, CancellationToken ct)
        => WorkspaceConnection.ConnectWithinTcpBudgetAsync(
            client.ConnectAsync, _tcpWatch, $"{_config.Hostname}:{_config.Port}", host, ct);

    /// <summary>After the login worked: keeps the password the person asked to remember.</summary>
    public Task KeepLoginPasswordAsync(CancellationToken ct)
        => _prompter?.LoginPasswords?.CommitAsync(ct) ?? Task.CompletedTask;

    public void Dispose()
    {
        _tcpWatch.Dispose();
        MachineClock.Dispose();
    }
}
