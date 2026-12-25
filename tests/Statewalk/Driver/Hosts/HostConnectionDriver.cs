using System.Text.Json.Nodes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/host-connection.kdl against the real <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>, over the fake
/// host and the jumping clock its unit tests use (<see cref="FakeHostManager"/>), and models/host-connection-ssh.kdl
/// against the real <see cref="WorkspaceConnectionManager"/> (<see cref="ModelHost"/>). The clock jumps to the end of every
/// wait, so whatever the manager means to do later it does at once: after each step it is either asking the fake host
/// for a connect, which is held until the scenario says what the host does, or doing nothing at all.
///
/// The user's acts are the calls the window makes: Reconnect now is TriggerReconnect, then a connect when that started
/// nothing (connection:reconnect); Stop trying is CancelReconnect; Disconnect is Disconnect; opening a terminal is
/// OpenedByUser with the disconnects the window has heard of, AskedFor and a connect (sm:connect). A late open is the
/// same with what the window knew before the last disconnect; a background connect is the connect alone. The window's connect once a host's setup is done (HostSetupResolved) is the
/// driver's. Observed: the last ConnectionStateChanged, and what the connect being asked for may do.
/// </summary>
abstract class HostConnectionDriver(ModelHost host) : IScenarioDriver
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private sealed record Ask(ModelHost.Connect Connect, TaskCompletionSource Answer)
    {
        public RemoteConnectPolicy Policy => Connect.Connection.ConnectPolicy;
        public bool Open => !Answer.Task.IsCompleted && !Connect.Gone();
    }

    private readonly ISessionBridgeManager _manager = host.Manager;
    private readonly string _key = host.Key;
    private ConnectionStateChangedEventArgs? _last;
    private readonly object _gate = new();
    private readonly List<Task> _connects = [];
    private Ask? _ask;
    private int _asks;
    private bool _needed = true;
    private int _setupResolved;
    private readonly List<string> _heardOf = []; // the disconnects, as ConnectionStateChanged names them
    private string[] _heardOfBeforeTheLast = [];

    public async Task<Reply?> StartAsync()
    {
        _manager.HostNeeded = _ => Volatile.Read(ref _needed);
        _manager.HostSetupResolved += (_, _) => { Connect(); Interlocked.Increment(ref _setupResolved); };
        _manager.ConnectionStateChanged += (_, e) =>
        {
            if (e.DisconnectId is { } id) lock (_gate) _heardOf.Add(id);
            Volatile.Write(ref _last, e);
        };
        await _manager.GetOrCreateBridgeAsync(host.Config).WaitAsync(Bound);
        host.Answer = connect =>
        {
            var ask = new Ask(connect, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (_gate) { _ask = ask; _asks++; }
            return ask.Answer.Task;
        };
        return null;
    }

    public void Dispose() => host.Dispose();

    private Task<ISessionBridge> Connect()
    {
        var connect = _manager.GetOrCreateBridgeAsync(host.Config);
        _ = connect.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        lock (_gate) _connects.Add(connect);
        return connect;
    }

    private Ask? Open { get { lock (_gate) return _ask is { Open: true } ask ? ask : null; } }

    /// <summary>A connect or the reconnect loop is still running.</summary>
    private bool Connecting
    {
        get
        {
            lock (_gate) if (_connects.Any(c => !c.IsCompleted)) return true;
            return !host.Loop.IsCompleted;
        }
    }

    /// <summary>Waits until the manager asks the host for a connect, or has nothing left running.</summary>
    private async Task SettleAsync()
    {
        var until = DateTime.UtcNow + Bound;
        while (true)
        {
            // Read before the ask: what ends between the two reads is asked about again.
            var busy = Connecting || host.WatchingSetup;
            if (Open is not null)
            {
                // The question whether the host is set up can be out before the connect that found it missing has said so.
                if (!(host.WatchingSetup && Connecting)) return;
            }
            else if (!busy) return;
            if (DateTime.UtcNow > until) throw new TimeoutException("the manager neither asked the host nor stopped");
            await Task.Delay(1);
        }
    }

    /// <summary>After the manager was told to stop or replace the question whether the host is set up: waits for that question to go.</summary>
    private async Task SettleAfterAsync(Ask? setupQuestion)
    {
        var until = DateTime.UtcNow + Bound;
        while (setupQuestion is { Open: true } && DateTime.UtcNow < until) await Task.Delay(1);
        await SettleAsync();
    }

    private Ask? SetupQuestion => host.WatchingSetup ? Open : null;

    private async Task AnswerAsync(Exception? failure)
    {
        var ask = Open ?? throw new InvalidOperationException("no connect is being asked for");
        if (failure is null) ask.Answer.SetResult(); else ask.Answer.SetException(failure);
        await SettleAsync();
    }

    private static Exception Failure(ConnectionFailureReason reason) => reason == ConnectionFailureReason.HostSetupNeeded
        ? ConnectionFailedException.HostSetupNeeded(new HostSetupProblem(HostSetupKind.MissingLibrary, "libicu is not installed", null, null), null)
        : new ConnectionFailedException(reason);

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "linkLost":
                if (_manager.TryGetConnectedBridge(host.Config) is not RemoteConnectionBase live)
                    return Reply.Fault("nothing is connected");
                live.EndForReplacement("the link dropped"); // raises Disconnected, as the bridge does when it ends
                await SettleAsync();
                return Reply.Done();
            case "attemptFails" or "probeFindsNothing" or "probeUnneeded" or "connectFails":
                await AnswerAsync(Failure(ConnectionFailureReason.HostUnreachable));
                return Reply.Done();
            case "rampEnds" or "rampEndsUnneeded":
                do await AnswerAsync(Failure(ConnectionFailureReason.HostUnreachable));
                while (Open is { Policy: RemoteConnectPolicy.Full } && _asks < 200);
                return Reply.Done();
            case "probeFindsNoServer":
                await AnswerAsync(Failure(ConnectionFailureReason.DaemonNotRunning));
                return Reply.Done();
            case "signInRefused":
                await AnswerAsync(Failure(ConnectionFailureReason.AuthFailed));
                return Reply.Done();
            case "setupMissing":
                await AnswerAsync(Failure(ConnectionFailureReason.HostSetupNeeded));
                return Reply.Done();
            case "hostAnswers":
                await AnswerAsync(null);
                return Reply.Done();
            case "setupInstalled":
                var resolved = Volatile.Read(ref _setupResolved);
                (Open ?? throw new InvalidOperationException("nobody asks whether the host is set up")).Answer.SetResult();
                var until = DateTime.UtcNow + Bound;
                while (Volatile.Read(ref _setupResolved) == resolved)
                {
                    if (DateTime.UtcNow > until) return Reply.Fault("the host's setup was never seen as done");
                    await Task.Delay(1);
                }
                await SettleAsync();
                return Reply.Done();
            case "hoursPass":
                host.Clock.Jump(TimeSpan.FromHours(10));
                await SettleAsync();
                return Reply.Done();
            case "lastPaneCloses":
                Volatile.Write(ref _needed, false);
                return Reply.Done();

            case "reconnectNow" or "reconnectAfterLeaving":
            {
                var (before, setup) = (host.Loop, SetupQuestion);
                if (_manager.TriggerReconnect(_key)) await before.WaitAsync(Bound);
                else Connect();
                await SettleAfterAsync(setup);
                return Reply.Done();
            }
            case "openTerminal" or "lateOpen" or "backgroundConnect":
            {
                var (before, setup) = (host.Loop, SetupQuestion);
                if (r.Action != "backgroundConnect")
                {
                    string[] seen;
                    lock (_gate) seen = r.Action == "lateOpen" ? _heardOfBeforeTheLast : [.. _heardOf];
                    _manager.OpenedByUser(_key, seen);
                    if (_manager.AskedFor(_key)) await before.WaitAsync(Bound);
                }
                var connect = Connect();
                if (connect.IsFaulted && connect.Exception.InnerException is ConnectionFailedException { Reason: ConnectionFailureReason.DetachedByUser } held)
                    return Reply.Refused("detached-by-user", held.Message);
                if (r.Action != "backgroundConnect") Volatile.Write(ref _needed, true);
                await SettleAfterAsync(setup);
                return Reply.Done();
            }
            case "stopTrying":
            {
                var (before, setup) = (host.Loop, SetupQuestion);
                _manager.CancelReconnect(_key);
                await before.WaitAsync(Bound);
                await SettleAfterAsync(host.WatchingSetup ? null : setup);
                return Reply.Done();
            }
            case "disconnect":
            {
                var (before, setup) = (host.Loop, SetupQuestion);
                Task[] connects;
                lock (_gate) (connects, _heardOfBeforeTheLast) = ([.. _connects], [.. _heardOf]);
                _manager.Disconnect(_key);
                await before.WaitAsync(Bound);
                await Task.WhenAll(connects).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(Bound);
                await SettleAfterAsync(host.WatchingSetup ? null : setup);
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Pane") return Task.FromResult(Reply.Ok(_needed ? "Needed" : "Unneeded"));
        if (machine == "Memory") return Task.FromResult(Reply.Ok(host.Remembers ? "Remembered" : "Forgotten"));
        var may = Open?.Policy switch
        {
            null => "nothing",
            RemoteConnectPolicy.AttachOnly => "attach-only",
            _ => "full",
        };
        return Task.FromResult(Reply.Ok(Shown(), new Dictionary<string, JsonNode?> { ["may"] = may }));
    }

    private string Shown()
    {
        var last = Volatile.Read(ref _last)!;
        switch (last.State)
        {
            case ConnectionStateKind.Connected:
                return _manager.TryGetConnectedBridge(host.Config) is null ? "Connected(no connection)" : "Connected";
            case ConnectionStateKind.Connecting: return "Connecting";
            case ConnectionStateKind.Reconnecting:
                return !last.Away ? "Reconnecting"
                    : last.FailureReason == ConnectionFailureReason.DaemonNotRunning ? "AwayNoServer" : "Away";
            // A connect the disconnect cancelled reports its own end, before or after Disconnected.
            case ConnectionStateKind.Disconnected or ConnectionStateKind.Failed when host.Disconnected:
                return "Disconnected";
            case ConnectionStateKind.Disconnected: return "LeftAlone";
        }
        return last.FailureReason switch
        {
            ConnectionFailureReason.AuthFailed => "NeedsUser",
            ConnectionFailureReason.HostSetupNeeded when host.WatchingSetup => "NeedsSetup",
            _ => "Failed",
        };
    }
}

/// <summary>models/host-connection.kdl: the rule every host shares, over the fake host.</summary>
sealed class SharedHostConnectionDriver() : HostConnectionDriver(ModelHost.Shared())
{
    public const string Fixture = "host-connected";
}

/// <summary>models/host-connection-ssh.kdl: the SSH manager itself; nothing is dialled, the scenario answers each connect.</summary>
sealed class SshHostConnectionDriver() : HostConnectionDriver(ModelHost.Ssh())
{
    public const string Fixture = "ssh-host-connected";
}
