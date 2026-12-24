using System.Net.Sockets;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/live-upgrade-rollback.kdl: real session servers over one temp state root, each bound to the root's own socket, and one
/// real terminal (<c>cat</c>). The old one runs <c>UpgradeAsync</c>; the driver is the new one's Program and takes its steps one
/// at a time.
///
/// Bindings: begin = UpgradeAsync up to the new server's <c>LiveUpgradeLaunch.ReceiveIfAskedAsync</c> returning, which is when the
/// path is free; newBinds, otherBinds and refused = <c>StartAsync</c> of a server on the same path; otherBindsMute = a socket
/// bound there that accepts and never answers, as a server's does until it has started; serves = <c>CompleteAsync</c>;
/// servesUnheard = the same with its last message lost; fails and refused = what Program does when it cannot go on
/// (<c>AbandonEndpointAsync</c>, then <c>AbortAsync</c>); dies = the exchange closed without a word.
/// Observed: <c>health</c> through the socket, and which servers hold the terminal and read it.
/// </summary>
sealed class LiveUpgradeRollbackDriver : IScenarioDriver
{
    public const string Fixture = "a-server-hands-over";

    private readonly Daemon _old;
    private readonly Daemon _new;
    private readonly Daemon _other;
    private LiveUpgradeLaunch? _launch;
    private Task<Daemon.UpgradeOutcome>? _upgrade;
    private Socket? _mute;
    private bool _othersPath, _newsPath;

    public LiveUpgradeRollbackDriver()
    {
        // The servers of every scenario share this process, and with it one instance id.
        Daemon.ForgetLineageForTests();
        _old = Daemon.CreateIsolatedForTests();
        _old.KeepStateRootOnDisposeForTests = true;
        _new = Daemon.CreateSuccessorForTests(_old);
        _other = Daemon.CreateSuccessorForTests(_old);
        _other.KeepStateRootOnDisposeForTests = true;
    }

    public void Dispose()
    {
        _launch?.Dispose();
        _mute?.Dispose();
        foreach (var server in new[] { _old, _other, _new }) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static SessionRpcHandler Sessions(Daemon server) => (SessionRpcHandler)server.HandlerFor("session.create")!;

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("a terminal moves by its descriptor on Linux only");
        await _old.StartAsync();
        var made = await Rpc.CallAsync(Sessions(_old), new Peer(), "session.create",
            new JsonObject { ["command"] = "cat", ["cwd"] = "/", ["cols"] = 80, ["rows"] = 24 });
        return Rpc.Refusal(made) is { } no ? Reply.Fault($"session.create refused: {no.Code}") : null;
    }

    /// <summary>The old server's own account of how it ended.</summary>
    private async Task<Reply> EndedAsync(bool moved)
    {
        var outcome = await _upgrade!.WaitAsync(TimeSpan.FromSeconds(60));
        return outcome.Upgraded == moved ? Reply.Done() : Reply.Refused(outcome.Upgraded ? "moved" : outcome.Stage ?? "failed", outcome.Reason ?? "");
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "begin":
            {
                var received = new TaskCompletionSource<LiveUpgradeLaunch?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _upgrade = _old.UpgradeAsync(path =>
                {
                    _ = Task.Run(async () =>
                    {
                        try { received.SetResult(await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path])); }
                        catch (Exception ex) { received.SetException(ex); }
                    });
                    return 0;
                }, CancellationToken.None);
                if (await Task.WhenAny(received.Task, _upgrade).WaitAsync(TimeSpan.FromSeconds(60)) == _upgrade)
                    return Reply.Fault($"the upgrade ended before it began: {(await _upgrade).Reason}");
                _launch = await received.Task;
                return Reply.Done();
            }
            case "newBinds":
                await _new.StartAsync();
                _newsPath = true;
                return Reply.Done();
            case "otherBinds":
                await _other.StartAsync();
                _othersPath = true;
                return Reply.Done();
            case "otherBindsMute":
                _mute = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                _mute.Bind(new UnixDomainSocketEndPoint(_old.SocketPath));
                _mute.Listen(16);
                return Reply.Done();
            case "serves":
                await _launch!.CompleteAsync(_new);
                return await EndedAsync(moved: true);
            case "servesUnheard":
                LiveUpgradeFaults.Override = "adopter-word-lost";
                try { await _launch!.CompleteAsync(_new); }
                finally { LiveUpgradeFaults.Override = null; }
                _launch.Dispose();
                return await EndedAsync(moved: true);
            case "refused":
                try
                {
                    await _new.StartAsync();
                    return Reply.Fault("two servers bound one path");
                }
                catch (SocketInUseException) { }
                return await GiveUpAsync(says: true);
            case "fails":
                return await GiveUpAsync(says: true);
            case "dies":
                return await GiveUpAsync(says: false);
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> GiveUpAsync(bool says)
    {
        await _new.AbandonEndpointAsync();
        if (says) await _launch!.AbortAsync("the scenario");
        else _old.AdopterLives = _ => false; // it is no process of its own here
        _launch!.Dispose();
        _newsPath = false;
        return await EndedAsync(moved: false);
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var old = Sessions(_old).HandoverCandidates();
        var next = Sessions(_new).HandoverCandidates();
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Handover" => _upgrade is null ? "Before" : !_upgrade.IsCompleted ? "Released" : _old.HandedOver ? "Moved" : "Kept",
            "Path" => !File.Exists(_old.SocketPath) ? "Free" : _mute is not null ? "Mute" : _othersPath ? "Other" : _newsPath ? "New" : "Old",
            _ => (old.Count, next.Count) switch
            {
                (1, 0) => old[0].IsFrozen ? "Paused" : "Old",
                (0, 1) => next[0].IsFrozen ? "Paused" : "New",
                (1, 1) => "Both",
                (0, 0) => "Nobody",
                var (o, n) => $"Other({o} and {n})",
            },
        }));
    }
}
