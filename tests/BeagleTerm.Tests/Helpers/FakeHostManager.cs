using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.Tests.Helpers;

internal sealed record FakeHostConfig(string Key) : TransportConfig
{
    public override string Kind => "fake";
    public override string? ConnectionKey => Key;
    public override string HostLabel => Key;
}

internal sealed class FakeHostConnection(string host) : RemoteConnectionBase
{
    private volatile bool _connected = true;
    private volatile bool _disposed;

    public bool Connected => _connected;
    /// <summary>What a bootstrap records on a host that is marked to keep an early build.</summary>
    public void Keeps(BeagleTerm.Utilities.EarlyBuildMark mark) => EarlyBuild = mark;
    public bool Disposed => _disposed;
    public override string Host => host;
    public override void Dispose() { _connected = false; _disposed = true; }
    protected override bool IsConnected => _connected;
    internal override bool IsBridgeClosed => false;
    protected override string NotConnectedMessage => "not connected";
    protected override int BridgeVerifyTimeoutMs => 1000;
    protected override void LogBridge(string message) { }
    protected override string WatchdogDeadReason => "watchdog";
    protected override string BridgeExitedImmediatelyMessage => "exited";
    protected override Exception BridgeVerifyFailure(string message) => new IOException(message);
    protected override bool OnDisconnecting(TransportDisconnectedEventArgs e) { _connected = false; return true; }
    protected override Task<bool?> ProbeSocketAliveAsync(CancellationToken ct) => Task.FromResult<bool?>(null);
    /// <summary>Its server refuses the live upgrade this connect came for, and answers each request with <paramref name="answer"/>.</summary>
    public void RefusesTheUpgrade(Func<string, object> answer)
    {
        Answers(answer);
        RecordFailedUpgrade("new-build", "the session server could not be upgraded live", liveRefused: true);
    }

    /// <summary>Its server answers each request with <paramref name="answer"/>.</summary>
    public void Answers(Func<string, object> answer)
    {
        var replies = Channel.CreateUnbounded<string>();
        _bridge = new SessionBridge(async ct => await replies.Reader.ReadAsync(ct), (line, _) =>
        {
            if (JsonRpcProtocol.TryParseRequest(line) is { Id: not null } request)
                replies.Writer.TryWrite(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = request.Id, result = answer(request.Method) }));
            return Task.CompletedTask;
        }, host);
        _bridge.StartReading();
    }

    public void Drop() => OnBridgeDisconnected(this, new TransportDisconnectedEventArgs("asleep"));
}

/// <summary>
/// The real <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/> over a host that is a function, on a clock that
/// jumps. <c>AwayHostTests</c> runs it, and so does the statewalk driver (tests/Statewalk, which compiles this file).
/// </summary>
internal sealed class FakeHostManager : RemoteConnectionManagerBase<FakeHostConnection, FakeHostConfig>
{
    public readonly JumpingTimeProvider Clock = new();
    public readonly List<RemoteConnectPolicy> Policies = [];
    public readonly List<ConnectionStateChangedEventArgs> States = [];
    public int Reconnected, GaveUp;

    /// <summary>What the host does with a connect; throws while it is absent.</summary>
    public Func<FakeHostConnection, Task> Host = _ => Task.CompletedTask;

    /// <summary>Called whenever the manager asks whether a connection is usable: between its own steps.</summary>
    public Action<FakeHostConnection>? Checking;

    /// <summary>Called with each reconnect loop's CTS as it is made.</summary>
    public Action<CancellationTokenSource>? LoopCreated;

    /// <summary>Called with the attempt's number when a loop has looked that the key is still its own, right before it says so.</summary>
    public Action<int>? AttemptStarting;

    /// <summary>Called once a dropped connection is out of the registry and before its reconnect loop is started.</summary>
    public Action? Evicted;

    /// <summary>Called with each reconnect loop's CTS at the very end of its <c>finally</c>, before its bookkeeping goes.</summary>
    public Action<CancellationTokenSource>? LoopEnding;

    public FakeHostManager()
    {
        BackoffTime = Clock;
        AwayJitter = () => 0.5;
        HostNeeded = _ => true;
        ConnectionStateChanged += (_, e) => { lock (States) States.Add(e); };
        BridgeReconnected += (_, _) => Interlocked.Increment(ref Reconnected);
        BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref GaveUp);
    }

    public override TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromMinutes(2);
    protected override string LogPrefix => "FakeHostManager";
    protected override string ReconnectFailedMessage => "fake reconnect failed";
    protected override string BuildKey(FakeHostConfig config) => config.Key;
    protected override bool IsConnected(FakeHostConnection connection)
    {
        Checking?.Invoke(connection);
        return connection.Connected;
    }
    protected override FakeHostConfig GetConfig(FakeHostConnection connection) => new(connection.Host);
    protected override FakeHostConnection CreateConnection(string key, FakeHostConfig config)
    {
        var connection = new FakeHostConnection(key);
        connection.Disconnected += OnConnectionDisconnected;
        return connection;
    }

    protected override Task BootstrapAsync(FakeHostConnection connection, CancellationToken ct,
        IProgress<ConnectionProgress>? progress)
    {
        lock (Policies) Policies.Add(connection.ConnectPolicy);
        progress?.Report(new ConnectionProgress("probe", "Probing..."));
        return Host(connection).WaitAsync(ct);
    }

    protected override CancellationTokenSource CreateReconnectCts(string key)
    {
        var cts = base.CreateReconnectCts(key);
        LoopCreated?.Invoke(cts);
        return cts;
    }

    protected override void OnConnectionDropped(string? key, FakeHostConnection connection)
    {
        base.OnConnectionDropped(key, connection);
        if (key is not null) Evicted?.Invoke();
    }

    protected override void OnReconnectAttemptStarting(string key, int attempt)
    {
        base.OnReconnectAttemptStarting(key, attempt);
        AttemptStarting?.Invoke(attempt);
    }

    /// <summary>Called by a Disconnect once it has cancelled and evicted everything, before it tells the tab.</summary>
    public Action? Leaving;

    protected override void OnDisconnectedByUser(string connectionKey)
    {
        base.OnDisconnectedByUser(connectionKey);
        Leaving?.Invoke();
    }

    public Task Loop(string key) => ReconnectLoopOf(key);
    /// <summary>"Reconnect now" as both transports do it: a new loop takes over, whatever the running one is doing.</summary>
    public void ReplaceLoop(string key) => StartReconnect(key, new FakeHostConfig(key), supersede: true);

    /// <summary>"Reconnect now": a new loop in place of whatever loop the key has.</summary>
    public bool ReconnectNow(string key) => StartReconnect(key, new FakeHostConfig(key), supersede: true);

    /// <summary>"Reconnect now" over a connection that is there, as SSH does it: the connection goes, a new loop starts.</summary>
    public bool ReconnectAfresh(string key) { RemoveConnection(key); return ReconnectNow(key); }

    protected override void OnReconnectLoopEnded(string key, CancellationTokenSource cts)
    {
        LoopEnding?.Invoke(cts);
        base.OnReconnectLoopEnded(key, cts);
    }
    public bool IsPublished(string key, FakeHostConnection connection)
        => Connections.TryGetValue(key, out var live) && ReferenceEquals(live, connection);
    public List<ConnectionStateChangedEventArgs> StatesSoFar() { lock (States) return [.. States]; }
    public List<RemoteConnectPolicy> PoliciesSoFar() { lock (Policies) return [.. Policies]; }
}
