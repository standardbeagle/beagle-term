using BeagleTerm.Mosh;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer.Mosh;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Sessions;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A session on a host reached with Mosh (docs/features/mosh.md): an address and the terminals on it. It has no shell of its own,
/// here or there, so nothing typed for the host can run on this computer.
/// </summary>
internal sealed partial class SessionManagerInstance
{
    private readonly MoshTransportConfig? _mosh;

    /// <summary>The terminal whose server the connect started, until a window asks for it.</summary>
    private MoshPtyConnection? _firstTerminal;

    internal MoshTransportConfig? Mosh => _mosh;

    /// <summary>What it works on is another computer, so this one's folders, variables and programs say nothing about it.</summary>
    internal bool IsElsewhere => ConnectionKind.IsOnAnotherComputer();

    /// <summary>Why nothing but terminals can be had there from this server; null for a session of this computer.</summary>
    internal string? HostWorkRefusal => _remote?.Config.HostWorkRefusal ?? _mosh?.HostWorkRefusal;

    /// <summary>The other computer's name; null for a session of this one.</summary>
    internal string? HostLabelElsewhere => _remote?.Config.HostLabel ?? _mosh?.HostLabel;

    /// <summary>Whether a terminal for <paramref name="command"/> can't be had without a server the window starts for it.</summary>
    internal bool NeedsMoshStart(string? command) =>
        _mosh is not null && !(command is null && Volatile.Read(ref _firstTerminal) is { HasEnded: false });

    internal SessionManagerInstance(string sessionId, string clientId, MoshTransportConfig mosh, MoshPtyConnection? firstTerminal)
    {
        Id = sessionId;
        ClientId = clientId;
        ConnectionKind = ConnectionKind.Mosh;
        ConnectionUri = mosh.Uri!;
        Created = DateTime.UtcNow;
        _mosh = mosh;
        _firstTerminal = firstTerminal;
        ShellConfig = new ShellConfig { LoginShell = "sh" };
        _env = NewSessionEnvironment();
        _jobManager = new BeagleJobManager(() => Cwd, _env);
        _host = PowerShellHost.NotConnected(null, BeagleServices.Converters, $"mosh-{sessionId[..Math.Min(8, sessionId.Length)]}");
        _cwd = _host.GetCurrentDirectory();
        _console = new ConsoleProcess(sessionId);
    }

    private void DropFirstTerminal() => Interlocked.Exchange(ref _firstTerminal, null)?.Dispose();

    private void RefuseWithoutShell()
    {
        if (_mosh is { } mosh) throw new RemoteTerminalRefusedException("NoShell",
            $"Lines for {mosh.HostLabel} run in a terminal there; this one was not started.");
    }

    /// <summary>Every line gets a terminal over there, and the shell there reads it.</summary>
    private static CommandAliasResolver.PtyRoutingDecision RouteOverMosh(string command) => new(true, null, ["sh", "-c", command]);

    private SessionEnvironmentInfo EnvironmentOverMosh(MoshTransportConfig mosh) => new()
    {
        User = mosh.Username ?? "", Hostname = mosh.HostLabel, Cwd = Cwd, Home = "~", Platform = "Unix",
        PsVersion = "", LoginShell = ShellConfig.LoginShell, ShellVersion = ShellConfig.ShellVersion,
    };

    /// <summary>
    /// A terminal on the host. Without a command it is the one the connect opened, when that still waits. Null: it needs a
    /// server of its own, which the window is to start (<see cref="Terminal.JsonRpcProtocol.MoshStartRequired"/>).
    /// </summary>
    /// <param name="start">The server the window has started for this command.</param>
    public async Task<ManagedProcess?> StartMoshTerminalAsync(string? command, string[]? args, MoshStart? start, int cols, int rows,
        string processId, Action<string, string, int>? onExited, CancellationToken ct)
    {
        var mosh = _mosh ?? throw new InvalidOperationException("Not a Mosh session");
        lock (_processAdmission)
        {
            ThrowIfStopping();
            _spawnsInFlight++;
        }
        MoshPtyConnection? connection = null;
        ManagedProcess? managed = null;
        try
        {
            RecordTerminal(processId, null, folder: null);
            if (start is not null)
                connection = await MoshPtyConnection.OpenAsync(mosh.HostLabel, start, cols, rows, SmRpcHandler.MoshAnswersWithin, ct).ConfigureAwait(false)
                    ?? throw new RemoteTerminalRefusedException(nameof(HostSetupKind.MoshUdpBlocked),
                        MoshServerLaunch.UdpBlocked(start.Hosts[0].Port, mosh.SshUri).Sentence(mosh.HostLabel));
            else if (command is null && Interlocked.Exchange(ref _firstTerminal, null) is { HasEnded: false } first)
            {
                connection = first;
                connection.Resize(cols, rows);
            }
            if (connection is null) return null;
            await _processGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_processAdmission) ThrowIfStopping();
                managed = PublishRemote(connection, command ?? "shell", args ?? [], cols, rows, processId, onExited);
                connection = null;
                return managed;
            }
            finally { _processGate.Release(); }
        }
        finally
        {
            connection?.Dispose();
            if (managed is null) Lifetimes?.Forget(BeagleTerm.Lifetimes.Thing.Terminal(processId));
            lock (_processAdmission) _spawnsInFlight--;
        }
    }
}
