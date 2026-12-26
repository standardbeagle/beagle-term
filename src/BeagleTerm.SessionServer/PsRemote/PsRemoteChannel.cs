using System.Management.Automation;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.PsRemote;

/// <summary>
/// The remote half of a <c>psremote://</c> session manager: the runspace on the other host, the
/// credential that opened it (in memory only, for a reopen), and what happens when the link drops.
///
/// <para>
/// Owned by the daemon's <see cref="SessionManagerInstance"/>, never by the GUI, so the remote
/// session outlives a page reload exactly as a local runspace does; a GUI disconnect releases the
/// manager and leaves this open. What ends it is the user's own stop, or the abandonment sweep.
/// </para>
/// <para>
/// Recovery differs by transport, and the console says which happened:
/// <list type="bullet">
/// <item>WSMan keeps a session the client lost hold of as a <i>disconnected</i> session on the
/// server. A drop is answered by <see cref="Runspace.Connect"/> on the same runspace, and the
/// command that was running resumes into the same block (<see cref="PowerShellHost.ResumeDisconnected"/>).
/// A runspace the SDK reports Broken is looked up on the server by instance id and reattached; a
/// daemon restart does the same from the id recorded in <see cref="PsRemoteLedger"/>.</item>
/// <item>SSH has no such thing: a broken link is a new session, and variables, modules and the
/// running command are gone. The console says so rather than present it as the old one.</item>
/// </list>
/// </para>
/// </summary>
internal sealed class PsRemoteChannel : IDisposable
{
    private readonly EventSubscriptionTracker _tracker = new(m => ServerLog.Log(m, "psremote"));
    private IDisposable? _stateSubscription;
    private int _disposed;
    // Set while THIS process disconnects the runspace on purpose (daemon exit), so the state
    // change that follows is not read as a drop.
    private volatile bool _releasing;
    private volatile bool _keepOnHost;

    public PsRemoteTransportConfig Config { get; }

    /// <summary>The credential that opened the session. Never logged, never sent anywhere but WinRM.</summary>
    private PSCredential? _credential;

    /// <summary>The host over the CURRENT runspace; replaced by <see cref="RecoverAsync"/> when a new one is opened.</summary>
    public PowerShellHost Host { get; private set; }

    /// <summary>
    /// The remote side's identity, read once at open: user, machine, home, platform, PowerShell version. While
    /// <see cref="AskWhatWasPutOff"/> has something to ask, what is known without asking.
    /// </summary>
    public PsRemoteEndpoint Endpoint { get; private set; }

    // The session has not been asked what it is: a command ran in it, or the link went before the answer.
    private volatile bool _endpointUnasked = true;

    /// <summary>
    /// A command that was still running in a disconnected session this channel reattached to (a
    /// daemon restart, or a session started outside BeagleTerm). Taken once by the owner, which
    /// drains its output into the console.
    /// </summary>
    public System.Management.Automation.PowerShell? TakeResumedCommand() => Interlocked.Exchange(ref _resumed, null);
    private System.Management.Automation.PowerShell? _resumed;

    /// <summary>True when this channel came up by reattaching to a session that already existed on the server.</summary>
    public bool Reattached { get; private set; }

    /// <summary>
    /// True when a session this server held before was no longer on the host, so this is a new one: its variables,
    /// modules and running command are gone, and the user has to be told.
    /// </summary>
    public bool ReplacedLostSession { get; private init; }

    /// <summary>How long the host keeps this session after a lost connection; null when it keeps none (SSH).</summary>
    public PsRemoteIdleLimit? IdleLimit => PsRemoteIdleLimit.Of(Host.GetRunspace(), Config);

    /// <summary>What on the host rules a terminal out there; null when nothing is known to.</summary>
    public PsRemoteTerminalBlock? TerminalBlock =>
        PsRemoteTerminalBlock.For(Config, Endpoint.LanguageMode, Endpoint.CommandsOnly, Endpoint.WindowsBuild);

    /// <summary>Raised (off any lock) when the link dropped without this process asking: the owner starts recovery.</summary>
    public event Action<PsRemoteChannel, RunspaceState>? Dropped;

    /// <summary>Raised when a runspace that was down is open again, also by a connect that nobody waits for any more.</summary>
    public event Action? CameUp;

    /// <summary>
    /// Taken over from another server, which kept its sign-in to itself, and not connected since: the address is known, nothing
    /// can run, and nothing is tried before somebody has signed in (<see cref="ConnectAsync"/>). The states of
    /// tests/Statewalk/models/checked/remote-manager-upgrade.kdl.
    /// </summary>
    public bool IsWaiting => _waiting;
    private volatile bool _waiting;

    /// <summary>The session on the host that a waiting channel looks for first; null when none is known.</summary>
    private Guid? _lookFor;

    public Guid InstanceId => Host.GetRunspace().InstanceId;

    /// <summary>The link is not there: nothing can run until <see cref="RecoverAsync"/> has brought it back.</summary>
    public bool LinkDown => Host.GetRunspace().RunspaceStateInfo.State is RunspaceState.Broken or RunspaceState.Disconnected
        or RunspaceState.Disconnecting or RunspaceState.Closed or RunspaceState.Closing;

    /// <summary>WSMan can keep a session across a drop or a daemon restart; SSH cannot.</summary>
    public bool CanReattach => Config.EffectiveTransport == PsRemoteTransport.WSMan;

    private readonly PsRemoteDialer _dialer;

    private PsRemoteChannel(PsRemoteTransportConfig config, PSCredential? credential, PowerShellHost host,
        PsRemoteEndpoint endpoint, PsRemoteDialer dialer, bool waiting = false)
    {
        _dialer = dialer;
        Config = config;
        _credential = credential;
        Host = host;
        Endpoint = endpoint;
        if (!waiting) Watch(host.GetRunspace());
        _waiting = waiting;
    }

    /// <summary>A channel for a session that an earlier server had open, which waits to be connected (<see cref="IsWaiting"/>).</summary>
    /// <param name="cwd">Where the session was on the host.</param>
    internal static PsRemoteChannel Waiting(PsRemoteTransportConfig config, string? cwd, string name, PsRemoteDialer dialer) =>
        new(config, null, PowerShellHost.NotConnected(cwd, BeagleServices.Converters, name), UnknownEndpoint(config, null), dialer, waiting: true);

    /// <summary>
    /// The holder of terminals on this connection's computer, signed in as this channel is. In a session of its own there: the
    /// channel's runs one command at a time. Refused: <see cref="RemoteTerminals.RemoteTerminalRefusedException"/>, or
    /// <see cref="PsRemoteException"/> while the channel waits for its sign-in.
    /// </summary>
    internal Task<(PtyHost.PtyHostClient Holder, RemoteTerminals.RemoteTargetInfo Info)> OpenHolderAsync(bool mayCompile, CancellationToken ct) =>
        _dialer.Holder(Config with { SessionInstanceId = null }, _credential, mayCompile, ct);

    /// <summary>
    /// Connects a waiting channel: picks <paramref name="reattachTo"/> (or the config's own <c>session=</c>) up again where the
    /// host still has it, else opens a new session. The caller holds the session's exec gate. A failure
    /// (<see cref="PsRemoteException"/>) leaves it waiting, and forgets the credential.
    /// </summary>
    internal async Task<PsRemoteRecovery> ConnectAsync(PSCredential? credential, Guid? reattachTo, CancellationToken ct)
    {
        if (!_waiting) throw new InvalidOperationException("The channel is connected");
        _credential = credential;
        _lookFor = reattachTo ?? Config.SessionInstanceId;
        try { return await RecoverAsync(mayReplaceHost: true, ct).ConfigureAwait(false); }
        finally { if (_waiting) _credential = null; }
    }

    /// <summary>
    /// Opens the channel: reattaches to <paramref name="reattachTo"/> (or the config's own
    /// <c>session=</c>) when the transport can and the session is still there, else opens a new one.
    /// The recorded session goes first: once the one a URI names was lost, the record names what took its place.
    /// Throws <see cref="PsRemoteException"/> only.
    /// </summary>
    public static Task<PsRemoteChannel> OpenAsync(PsRemoteTransportConfig config, PSCredential? credential,
        string name, Guid? reattachTo, CancellationToken ct) =>
        OpenAsync(config, credential, name, reattachTo, PsRemoteDialer.Real, ct);

    /// <summary>As above, reaching the host through <paramref name="dialer"/> (tests).</summary>
    internal static async Task<PsRemoteChannel> OpenAsync(PsRemoteTransportConfig config, PSCredential? credential,
        string name, Guid? reattachTo, PsRemoteDialer dialer, CancellationToken ct)
    {
        Runspace runspace;
        System.Management.Automation.PowerShell? resumed = null;
        var reattached = false;
        var lost = false;
        var target = reattachTo ?? config.SessionInstanceId;
        if (target is { } id && config.EffectiveTransport == PsRemoteTransport.WSMan)
        {
            try
            {
                (runspace, resumed) = await dialer.Reattach(config, credential, id, ct).ConfigureAwait(false);
                reattached = true;
            }
            catch (PsRemoteException ex) when (ex.Reason == PsRemoteFailure.SessionNotFound && config.SessionInstanceId != id)
            {
                // The session this daemon recorded is gone (it timed out on the server, or another
                // client took it). A new one is the honest answer; the caller says so.
                lost = true;
                ServerLog.Log($"psremote: recorded session {id:D} on {config.HostLabel} is gone; opening a new one", "psremote");
                runspace = await dialer.Open(config, credential, ct).ConfigureAwait(false);
            }
        }
        else
        {
            runspace = await dialer.Open(config, credential, ct).ConfigureAwait(false);
        }

        PowerShellHost host;
        try
        {
            host = PowerShellHost.ForRemoteRunspace(runspace, BeagleServices.Converters, name, busyIn: resumed is null ? null : "~");
        }
        catch (Exception ex)
        {
            try { runspace.Dispose(); } catch { }
            throw PsRemoteConnector.Classify(ex, config, credential);
        }

        var channel = new PsRemoteChannel(config, credential, host, UnknownEndpoint(config, null), dialer)
        {
            Reattached = reattached,
            ReplacedLostSession = lost,
        };
        channel._resumed = resumed;
        if (resumed is null) channel.AskEndpoint();
        return channel;
    }

    /// <summary>
    /// Brings the link back after <see cref="Dropped"/>. WSMan: reconnect the same runspace (a
    /// running command resumes), else reattach by instance id, else open anew. SSH: open anew.
    /// The caller holds the session's exec gate when a NEW host may replace <see cref="Host"/> —
    /// see <paramref name="mayReplaceHost"/>.
    /// </summary>
    /// <returns>What kind of recovery it was, for the console's System entry.</returns>
    public async Task<PsRemoteRecovery> RecoverAsync(bool mayReplaceHost, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        var runspace = Host.GetRunspace();

        if (CanReattach && runspace.RunspaceStateInfo.State == RunspaceState.Disconnected)
        {
            try
            {
                await Task.Run(runspace.Connect, ct).WaitAsync(ct).ConfigureAwait(false);
                var resumed = Host.ResumeDisconnected();
                return resumed ? PsRemoteRecovery.ReconnectedResumed : PsRemoteRecovery.Reconnected;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServerLog.Log($"psremote: reconnect of {Config.HostLabel} failed: " +
                    PsRemoteConnector.Redact(ex.Message, _credential), "psremote");
                if (!mayReplaceHost) throw PsRemoteConnector.Classify(ex, Config, _credential);
            }
        }

        if (!mayReplaceHost)
            return PsRemoteRecovery.NeedsReplacement;

        Runspace fresh;
        System.Management.Automation.PowerShell? resumedCommand = null;
        var outcome = PsRemoteRecovery.Reopened;
        if (CanReattach && (_waiting ? _lookFor : runspace.InstanceId) is { } last)
        {
            try
            {
                (fresh, resumedCommand) = await _dialer.Reattach(Config, _credential, last, ct)
                    .ConfigureAwait(false);
                outcome = PsRemoteRecovery.Reattached;
            }
            catch (PsRemoteException ex) when (ex.Reason == PsRemoteFailure.SessionNotFound)
            {
                fresh = await _dialer.Open(Config, _credential, ct).ConfigureAwait(false);
            }
        }
        else
        {
            fresh = await _dialer.Open(Config, _credential, ct).ConfigureAwait(false);
        }

        var cwd = Host.GetCurrentDirectory();
        var old = Host;
        var host = PowerShellHost.ForRemoteRunspace(fresh, BeagleServices.Converters, old.Name, busyIn: resumedCommand is null ? null : cwd);
        host.CommandsOnlyFor = old.CommandsOnlyFor; // the same endpoint, until it has been asked again
        _stateSubscription?.Dispose();
        Host = host;
        Interlocked.MemoryBarrier(); // the new host is visible before _disposed is read below
        try { old.Dispose(); } catch { }
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            Watch(fresh); // throws the same once the channel is let go of
            _waiting = false;
        }
        catch (ObjectDisposedException)
        {
            // Let go of while this was opening: whoever did it saw the old host, so the new one is let go of here.
            LetGo();
            throw;
        }
        if (resumedCommand is null) AskEndpoint();
        else _resumed = resumedCommand; // the same session: what was known of it holds
        // A new session starts in the remote home; put it back where the user was.
        if (outcome == PsRemoteRecovery.Reopened && !string.IsNullOrEmpty(cwd) && cwd != "~")
            host.SetCurrentDirectory(cwd);
        return outcome;
    }

    /// <summary>
    /// Lets go of the remote session without ending it where the transport can keep it (the daemon
    /// is exiting; a restart reattaches through <see cref="PsRemoteLedger"/>). True when it was kept.
    /// </summary>
    public bool ReleaseForReattach()
    {
        _keepOnHost = true;
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return false;
        _releasing = true;
        _stateSubscription?.Dispose();
        _tracker.Dispose();
        DisposeResumed();
        return LetGo();
    }

    /// <summary>Leaves the session on the host when the server is exiting and the transport can; else ends it.</summary>
    private bool LetGo() => _keepOnHost && CanReattach ? Host.ReleaseRemoteForReattach() : CloseHost();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _releasing = true;
        _stateSubscription?.Dispose();
        _tracker.Dispose();
        DisposeResumed();
        CloseHost();
    }

    private bool CloseHost()
    {
        try { Host.Dispose(); } catch { }
        return false;
    }

    private void DisposeResumed()
    {
        var resumed = Interlocked.Exchange(ref _resumed, null);
        try { resumed?.Dispose(); } catch { }
    }

    private void Watch(Runspace runspace)
    {
        EventHandler<RunspaceStateEventArgs> onState = (_, e) =>
        {
            var state = e.RunspaceStateInfo.State;
            if (_releasing || Volatile.Read(ref _disposed) == 1) return;
            if (state is RunspaceState.Broken or RunspaceState.Disconnected)
            {
                ServerLog.Log($"psremote: link to {Config.HostLabel} is {state}" +
                    (e.RunspaceStateInfo.Reason is { } why
                        ? $" ({why.GetType().Name}: {PsRemoteConnector.Redact(why.Message, _credential)})" : ""),
                    "psremote");
                ReportDropped(state);
            }
            else if (state is RunspaceState.Opened)
            {
                try { CameUp?.Invoke(); }
                catch (Exception ex) { ServerLog.Log($"psremote: link-up handler failed: {ex.GetType().Name}", "psremote"); }
            }
        };
        _stateSubscription = _tracker.Track(
            () => runspace.StateChanged += onState,
            () => runspace.StateChanged -= onState);
    }

    /// <summary>Raises <see cref="Dropped"/>; the runspace's own state change calls it, and a test standing in for one.</summary>
    internal void ReportDropped(RunspaceState state)
    {
        try { Dropped?.Invoke(this, state); }
        catch (Exception ex) { ServerLog.Log($"psremote: drop handler failed: {ex.GetType().Name}", "psremote"); }
    }

    /// <summary>
    /// Asks the session what it is, if that was put off because a command ran in it when it was found. The caller holds the
    /// session's exec gate, and no command runs. True when <see cref="Endpoint"/> was read now.
    /// </summary>
    internal bool AskWhatWasPutOff() => _endpointUnasked && !_waiting
        && Host.GetRunspace().RunspaceStateInfo.State == RunspaceState.Opened && AskEndpoint();

    /// <summary>Reads <see cref="Endpoint"/>. False when no answer came: what was known stays, and it is asked again.</summary>
    private bool AskEndpoint()
    {
        var host = Host;
        var answer = ProbeEndpoint(host, Config);
        _endpointUnasked = answer is null;
        if (answer is not { } endpoint) return false;
        // From here on nothing sent to a commands-only endpoint is a script (PsRemoteCommandLine).
        host.CommandsOnlyFor = endpoint.CommandsOnly ? Config.HostLabel : null;
        Endpoint = endpoint;
        return true;
    }

    /// <summary>
    /// The remote identity, in one round trip. Best effort: a field that cannot be read is the config's.
    /// The one script a connect sends, and the way a no-language endpoint is told apart: it has no
    /// command that reports its language mode, so the probe is a script, and NoLanguage refuses it at
    /// parse time — before anything runs, leaving the session as it was (the SDK's own
    /// RemoteSessionStateProxy tells NoLanguage apart the same way). Refused means commands only.
    /// Null when the question did not get there or its answer not back (the link is going or coming back, by
    /// <see cref="RecoverAsync"/> without the exec gate): that says nothing of the endpoint.
    /// </summary>
    private static PsRemoteEndpoint? ProbeEndpoint(PowerShellHost host, PsRemoteTransportConfig config)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = host.GetRunspace();
            // Works under a JEA endpoint's NoLanguage mode too: every value is a plain expression
            // or a variable the endpoint always defines; whatever it forbids comes back null.
            ps.AddScript(
                "[pscustomobject]@{ User = $env:USERNAME; UserAlt = $env:USER; Computer = $env:COMPUTERNAME; " +
                "ComputerAlt = $env:HOSTNAME; HomeDir = $HOME; Platform = $PSVersionTable.Platform; " +
                "Version = \"$($PSVersionTable.PSVersion)\"; Edition = $PSVersionTable.PSEdition; " +
                "BuildVersion = \"$($PSVersionTable.BuildVersion)\"; OS = $PSVersionTable.OS; " +
                "Language = \"$($ExecutionContext.SessionState.LanguageMode)\" }");
            var row = ps.Invoke().FirstOrDefault();
            string? Read(string name) => row?.Properties[name]?.Value?.ToString() is { Length: > 0 } v ? v : null;
            return new PsRemoteEndpoint(
                Read("User") ?? Read("UserAlt") ?? config.Username ?? "",
                Read("Computer") ?? Read("ComputerAlt") ?? config.Hostname,
                Read("HomeDir") ?? "~",
                Read("Platform") ?? (config.EffectiveTransport == PsRemoteTransport.WSMan ? "Win32NT" : "Unix"),
                Read("Version"),
                Read("Language"),
                PsRemoteTerminalBlock.WindowsBuild(Read("BuildVersion"), Read("OS")));
        }
        catch (RuntimeException ex) when (ex is not (PSRemotingTransportException or PSRemotingDataStructureException or PipelineStoppedException))
        {
            // A restricted endpoint may refuse scripts outright: the session still works for the
            // commands it does allow, so this is not a connect failure.
            return UnknownEndpoint(config, "Restricted");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"psremote: {config.HostLabel} did not say what its endpoint is ({ex.GetType().Name}); it is asked again before the next command", "psremote");
            return null;
        }
    }

    /// <summary>What the address alone says of the far side.</summary>
    private static PsRemoteEndpoint UnknownEndpoint(PsRemoteTransportConfig config, string? languageMode) =>
        new(config.Username ?? "", config.Hostname, "~",
            config.EffectiveTransport == PsRemoteTransport.WSMan ? "Win32NT" : "Unix", null, languageMode);
}

/// <summary>How a <see cref="PsRemoteChannel"/> reaches its host: opens a new session there, or picks one up by its id.</summary>
internal sealed record PsRemoteDialer(
    Func<PsRemoteTransportConfig, PSCredential?, CancellationToken, Task<Runspace>> Open,
    Func<PsRemoteTransportConfig, PSCredential?, Guid, CancellationToken, Task<(Runspace, System.Management.Automation.PowerShell?)>> Reattach)
{
    /// <summary>Finds or starts the holder of this connection's terminals. The flag: the user agreed to compiling there.</summary>
    public Func<PsRemoteTransportConfig, PSCredential?, bool, CancellationToken, Task<(PtyHost.PtyHostClient, RemoteTerminals.RemoteTargetInfo)>> Holder { get; init; } =
        RemoteTerminals.RemoteHolderLauncher.ConnectAsync;

    public static readonly PsRemoteDialer Real = new(PsRemoteConnector.OpenAsync, PsRemoteConnector.ReattachAsync);
}

/// <summary>Who and what is on the far side of a <see cref="PsRemoteChannel"/>.</summary>
internal sealed record PsRemoteEndpoint(
    string User, string Computer, string Home, string Platform, string? PsVersion, string? LanguageMode,
    int? WindowsBuild = null)
{
    /// <summary>A JEA or other constrained endpoint: scripts and most language features are refused there.</summary>
    public bool IsRestricted => LanguageMode is { } mode
        && !mode.Equals("FullLanguage", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An endpoint that takes plain command invocations only: NoLanguage (JEA's RestrictedRemoteServer),
    /// or one that refused the identity probe's script outright ("Restricted"). Constrained- and
    /// RestrictedLanguage endpoints still parse a script, so a typed line goes to them as one.
    /// </summary>
    public bool CommandsOnly => LanguageMode is { } mode
        && (mode.Equals("NoLanguage", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("Restricted", StringComparison.OrdinalIgnoreCase));
}

/// <summary>How a dropped link came back.</summary>
internal enum PsRemoteRecovery
{
    /// <summary>The same remote session reconnected; nothing was lost.</summary>
    Reconnected,
    /// <summary>The same session reconnected, and the command that was running resumed its output.</summary>
    ReconnectedResumed,
    /// <summary>The session still existed on the server and was picked up by instance id.</summary>
    Reattached,
    /// <summary>A new session replaced the lost one: state from before is gone.</summary>
    Reopened,
    /// <summary>Only a new host would bring it back, and the caller did not allow that here.</summary>
    NeedsReplacement,
}
