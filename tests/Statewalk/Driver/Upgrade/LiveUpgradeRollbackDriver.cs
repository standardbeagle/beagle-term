using System.Net.Sockets;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/live-upgrade-rollback.kdl: real session servers over one temp state root, each bound to the root's own socket, and one
/// real terminal (<c>cat</c>). The old one runs <c>UpgradeAsync</c>; the driver is the new one's Program and takes its steps one
/// at a time. Linux only.
///
/// Bindings: begin = UpgradeAsync up to <c>upgrade.path-freed</c>, after the path was given up; told = the rest of its way to the new server's
/// <c>LiveUpgradeLaunch.ReceiveIfAskedAsync</c> returning; cannotSave and cannotSaveOther = the same way with the backlog file not writable; newBinds, otherBinds and refused = <c>StartAsync</c> of a server on the same path; otherBindsMute = a socket
/// bound there that accepts and never answers, as a server's does until it has started; serves = <c>CompleteAsync</c>;
/// servesUnheard = the same with its last message lost; fails and refused = what Program does when it cannot go on
/// (<c>AbandonEndpointAsync</c>, then <c>AbortAsync</c>); dies and diesOther = the exchange closed without a word; muteEnds = that
/// socket closed and its file gone; muteAnswers = a server started in its place; takenBack and seesOther = <c>CheckEndpointAsync</c>; stop =
/// <c>RecordAndSaveOnSignal</c>, what a termination signal does first; calledOff and calledOffOther = the rest of the old one's way
/// after that; endsUndecided = <c>DisposeAsync</c> with no time left for the word, where ending the new server's process is
/// <c>AbandonEndpointAsync</c> and the exchange closed.
/// Observed: which server answers <c>health</c> at the path, which servers hold the terminal and read it, whether the old one is
/// displaced, what its mailboxes and resume records do with a program that ends, and whether a program of its own that cannot move
/// is on record as cut off.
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
    private bool _stopped, _told, _ended;
    private string _stays = "";
    // One for the whole run: building its PowerShell takes seconds.
    private static readonly Lazy<SessionManagerInstance> s_manager = new(() => new SessionManagerInstance("sm-statewalk-upgrade", "statewalk") { JobControlBash = () => null });
    private const string Donor = "donor", PathFreed = "upgrade.path-freed";
    private readonly SeamControl _seams = new();
    private readonly TaskCompletionSource<LiveUpgradeLaunch?> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
        _seams.Dispose();
        _launch?.Dispose();
        _mute?.Dispose();
        // The manager outlives the scenario, its program does not.
        foreach (var process in s_manager.Value.GetAllProcesses())
            try { process.Dispose(); } catch (Exception) { }
        _old.SessionManagersForTests.TryRemove(s_manager.Value.Id, out _);
        foreach (var server in new[] { _old, _other, _new }) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private ProcessMailboxes Mail => ((MessageRpcHandler)_old.HandlerFor("msg.send")!).Mailboxes;

    private static SessionRpcHandler Sessions(Daemon server) => (SessionRpcHandler)server.HandlerFor("session.create")!;

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("a terminal moves by its descriptor on Linux only");
        await _old.StartAsync();
        var made = await Rpc.CallAsync(Sessions(_old), new Peer(), "session.create",
            new JsonObject { ["command"] = "cat", ["cwd"] = "/", ["cols"] = 80, ["rows"] = 24 });
        if (Rpc.Refusal(made) is { } no) return Reply.Fault($"session.create refused: {no.Code}");
        // Its pipes are this server's own, so it cannot move.
        _old.SessionManagersForTests[s_manager.Value.Id] = s_manager.Value;
        var stays = await Rpc.CallAsync(_old.ProcessHandlerForTests, new Peer(), "process.spawn",
            new JsonObject { ["sessionManagerId"] = s_manager.Value.Id, ["command"] = "cat", ["cwd"] = "/", ["usePty"] = false });
        if (Rpc.Refusal(stays) is { } refused) return Reply.Fault($"process.spawn refused: {refused.Code}");
        _stays = stays.GetProperty("result").GetProperty("processId").GetString()!;
        return null;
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
                _seams.Arm(Donor, PathFreed);
                _upgrade = Task.Run(() =>
                {
                    SeamControl.Actor = Donor;
                    return _old.UpgradeAsync(path =>
                    {
                        _ = Task.Run(async () =>
                        {
                            try { _received.SetResult(await LiveUpgradeLaunch.ReceiveIfAskedAsync(["--daemon", "--adopt", path])); }
                            catch (Exception ex) { _received.SetException(ex); }
                        });
                        return 0;
                    }, CancellationToken.None);
                });
                return await _seams.UntilParkedAsync(Donor, PathFreed) ? Reply.Done() : Reply.Fault("the old server did not give up its path");
            }
            case "told":
            {
                if (!_seams.Go(Donor)) return Reply.Fault("no hand-over was under way");
                if (await Task.WhenAny(_received.Task, _upgrade!).WaitAsync(TimeSpan.FromSeconds(60)) == _upgrade)
                    return Reply.Fault($"the upgrade ended before it began: {(await _upgrade!).Reason}");
                _launch = await _received.Task;
                _told = true;
                return Reply.Done();
            }
            case "cannotSave" or "cannotSaveOther":
            {
                LiveUpgradeFaults.Override = "donor-backlog-not-saved";
                try
                {
                    if (!_seams.Go(Donor)) return Reply.Fault("no hand-over was under way");
                    return await EndedAsync(moved: false);
                }
                finally { LiveUpgradeFaults.Override = null; }
            }
            case "calledOff" or "calledOffOther":
                if (!_seams.Go(Donor)) return Reply.Fault("no hand-over was under way");
                await Task.WhenAny(_received.Task, _upgrade!).WaitAsync(TimeSpan.FromSeconds(60));
                if (_received.Task is { IsCompletedSuccessfully: true, Result: { } launch })
                {
                    _launch = launch;
                    return Reply.Refused("told", "a server that had begun to stop told the new one that the path is free");
                }
                return await EndedAsync(moved: false);
            case "endsUndecided":
            {
                var successorEnded = false;
                _old.HandoverStopBound = TimeSpan.Zero;
                _old.EndAdopter = (_, _) =>
                {
                    _new.AbandonEndpointAsync().GetAwaiter().GetResult();
                    _launch!.Dispose();
                    return successorEnded = true;
                };
                // Every scenario runs programs under it, so this server's end must not take it down.
                _old.SessionManagersForTests.TryRemove(s_manager.Value.Id, out _);
                var began = System.Diagnostics.Stopwatch.GetTimestamp();
                await _old.DisposeAsync();
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(began);
                _ended = true;
                // The server stops waiting for the outcome after 30 s; on a stalled machine that is no verdict on it.
                if (!successorEnded && took > TimeSpan.FromSeconds(25)) return Reply.Fault($"the old server's end took {took.TotalSeconds:0} s");
                return successorEnded ? await EndedAsync(moved: false) : Reply.Refused("left-running", "the old server ended and left the new one running");
            }
            case "newBinds":
                await _new.StartAsync();
                return Reply.Done();
            case "otherBinds":
                await _other.StartAsync();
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
            case "refused" or "refusedMute":
                try
                {
                    await _new.StartAsync();
                    return Reply.Fault("two servers bound one path");
                }
                catch (SocketInUseException) { }
                return await GiveUpAsync(says: true);
            case "fails":
                return await GiveUpAsync(says: true);
            case "dies" or "diesOther":
                return await GiveUpAsync(says: false);
            case "muteEnds":
                _mute!.Dispose();
                _mute = null;
                File.Delete(_old.SocketPath);
                return Reply.Done();
            case "muteAnswers":
                _mute!.Dispose();
                _mute = null;
                File.Delete(_old.SocketPath);
                await _other.StartAsync();
                return Reply.Done();
            case "seesOther":
                return await _old.CheckEndpointAsync(verify: false) is EndpointCheck.Displaced ? Reply.Done() : Reply.Refused("not-seen", "");
            case "takenBack":
                return await _old.CheckEndpointAsync(verify: false) is EndpointCheck.Restored ? Reply.Done() : Reply.Refused("not-taken-back", "");
            case "stop":
                _old.RecordAndSaveOnSignal();
                _stopped = true;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> GiveUpAsync(bool says)
    {
        await _new.AbandonEndpointAsync();
        if (says) await _launch!.AbortAsync("the scenario");
        else _old.AdopterLives = _ => false; // it is no process of its own here
        _launch!.Dispose();
        return await EndedAsync(moved: false);
    }

    private async Task<string> PathAsync()
    {
        if (!File.Exists(_old.SocketPath)) return "Free";
        if (_mute is not null) return "Mute";
        foreach (var (server, name) in new[] { (_old, "Old"), (_new, "New"), (_other, "Other") })
            if (await server.AnswersHereAsync(CancellationToken.None) is true) return name;
        return "Unanswered";
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var old = Sessions(_old).HandoverCandidates();
        var next = Sessions(_new).HandoverCandidates();
        return Reply.Ok(machine switch
        {
            "Handover" => _upgrade is null ? "Before" : _seams.ParkedAt(Donor) == PathFreed ? "Freed" : !_upgrade.IsCompleted ? "Released" : _old.HandedOver ? "Moved" : _ended ? "Stopped" : "Kept",
            "Path" => await PathAsync(),
            "Claim" => _old.Displaced ? "GivenUp" : "Held",
            "Stop" => _stopped ? "Begun" : "Running",
            "Records" => (Mail.IsFrozen, _old.KeepsResumeRecordsForTests, _old.ProcessHandlerForTests.Ledger!.HasOwnRecordForTests(_stays)) switch
            {
                (false, false, false) => "Own",
                (true, true, true) when _stopped => "Going",
                // Recorded just before the old server says that the path is free.
                (true, _, var cutOff) when !_stopped && cutOff == _told => "Paused",
                var (mail, records, cutOff) => $"Mixed(mail kept: {mail}, resume records kept: {records}, on record as cut off: {cutOff})",
            },
            _ => (old.Count, next.Count) switch
            {
                (1, 0) => old[0].IsFrozen ? "Paused" : "Old",
                (0, 1) => next[0].IsFrozen ? "Paused" : "New",
                (1, 1) => "Both",
                (0, 0) => _ended ? "Ended" : "Nobody",
                var (o, n) => $"Other({o} and {n})",
            },
        });
    }
}
