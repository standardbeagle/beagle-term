using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>One real connection manager with a host that is the scenario's, for <see cref="HostConnectionDriver"/>.</summary>
abstract class ModelHost : IDisposable
{
    /// <summary>A connect the host is asked for; <paramref name="Gone"/> says the manager ended it.</summary>
    public sealed record Connect(RemoteConnectionBase Connection, Func<bool> Gone);

    public readonly JumpingTimeProvider Clock = new();

    /// <summary>What the host does with a connect.</summary>
    public Func<Connect, Task> Answer = _ => Task.CompletedTask;

    public abstract ISessionBridgeManager Manager { get; }
    public abstract TransportConfig Config { get; }
    public string Key => Config.ConnectionKey!;
    public abstract Task Loop { get; }
    public abstract bool WatchingSetup { get; }
    public abstract bool Disconnected { get; }
    /// <summary>Whether Reconnect now could restart the connection by itself.</summary>
    public virtual bool Remembers => false;
    public abstract void Dispose();

    /// <summary>The shared rule over the unit tests' fake transport; WSL adds nothing to it.</summary>
    public static ModelHost Shared()
    {
        var manager = new FakeHostManager();
        var host = new Of<FakeHostConnection, FakeHostConfig>(manager, new FakeHostConfig("box"), _ => false);
        manager.Host = c => host.Answer(new Connect(c, () => c.Disposed));
        return host;
    }

    /// <summary>The SSH manager itself. Nothing is dialled: its connections are answered by the scenario.</summary>
    public static ModelHost Ssh()
    {
        var manager = new WorkspaceConnectionManager();
        var host = new Of<WorkspaceConnection, WorkspaceTransportConfig>(manager,
            new WorkspaceTransportConfig { Hostname = "host.invalid", Port = 22, Username = "nobody" }, manager.RemembersConfig);
        manager.HostForTest = (c, ct) => host.Answer(new Connect(c, () => ct.IsCancellationRequested)).WaitAsync(ct);
        return host;
    }

    private sealed class Of<TConn, TConfig> : ModelHost
        where TConn : RemoteConnectionBase
        where TConfig : TransportConfig
    {
        private readonly RemoteConnectionManagerBase<TConn, TConfig> _manager;
        private readonly Func<string, bool> _remembers;

        public Of(RemoteConnectionManagerBase<TConn, TConfig> manager, TConfig config, Func<string, bool> remembers)
        {
            (_manager, Config, _remembers) = (manager, config, remembers);
            manager.BackoffTime = Clock;
            manager.AwayJitter = () => 0.5;
        }

        public override ISessionBridgeManager Manager => _manager;
        public override TransportConfig Config { get; }
        public override Task Loop => _manager.ReconnectLoopOf(Key);
        public override bool WatchingSetup => _manager.IsWatchingSetup(Key);
        public override bool Disconnected => _manager.IsDetachedByUser(Key);
        public override bool Remembers => _remembers(Key);
        public override void Dispose() => _manager.Dispose();
    }
}
