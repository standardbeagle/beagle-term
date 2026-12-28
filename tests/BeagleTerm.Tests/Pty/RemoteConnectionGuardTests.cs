using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The pieces of the remote-connection connect path that must behave identically for SSH and
/// WSL and were not: asking before a deploy restarts a SERVING daemon, refusing to kill a
/// daemon over a verify that merely timed out, and never throwing synchronously from a
/// fire-and-forget send guard.
/// </summary>
public class RemoteConnectionGuardTests
{
    private const string Local = "aaaa1111";
    private const string Remote = "bbbb2222";
    private const string Embedded = "/embedded";

    private sealed class RecordingConfirmer : IServerReplacementConfirmer
    {
        private readonly bool _answer;
        public RecordingConfirmer(bool answer) => _answer = answer;

        public List<(string Key, ServerReplacementContext Context)> Calls { get; } = new();

        public Task<bool> ConfirmReplaceAsync(
            string connectionKey, ServerReplacementContext context, CancellationToken ct)
        {
            Calls.Add((connectionKey, context));
            return Task.FromResult(_answer);
        }
    }

    // --- Deploy confirmation: shared between SSH and WSL --------------------------------

    [Fact]
    public async Task Ssh_DeclinedReplacement_DoesNotDeploy()
    {
        // The regression: WorkspaceConnection's bootstrap never consulted the confirmer, so a
        // hash mismatch against a SERVING daemon killed it — and every session it held —
        // without asking. Same decision through the same hoisted step as WSL now.
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            ReplacementConfirmer = confirmer
        };

        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: true);
        Assert.True(decision.ReplacesRunningServer);

        var proceed = await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None);

        Assert.False(proceed);
        var call = Assert.Single(confirmer.Calls);
        Assert.Equal(connection.ConnectionKey, call.Key);
        Assert.Equal(Local, call.Context.LocalVersion);
        Assert.Equal(Remote, call.Context.RemoteVersion);
    }

    [Fact]
    public async Task Ssh_ApprovedReplacement_Deploys()
    {
        var confirmer = new RecordingConfirmer(answer: true);
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            ReplacementConfirmer = confirmer
        };

        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: true);

        Assert.True(await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None));
        Assert.Single(confirmer.Calls);
    }

    [Fact]
    public async Task Ssh_DownDaemon_NeverAsks()
    {
        // A daemon that is DOWN can be replaced freely — nothing running is lost, so nothing to ask.
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            ReplacementConfirmer = confirmer
        };

        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false);
        Assert.True(decision.NeedsDeploy);
        Assert.False(decision.ReplacesRunningServer);

        Assert.True(await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None));
        Assert.Empty(confirmer.Calls);
    }

    [Fact]
    public async Task Wsl_DeclinedReplacement_DoesNotDeploy()
    {
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = new WslConnection(new WslTransportConfig { Distro = "Ubuntu" })
        {
            ReplacementConfirmer = confirmer
        };

        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: true);

        Assert.False(await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None));
        var call = Assert.Single(confirmer.Calls);
        Assert.Equal(connection.ConnectionKey, call.Key);
    }

    // --- Deploy confirmation: the person is not on the connect clock --------------------

    private sealed class SlowConfirmer : IServerReplacementConfirmer
    {
        private readonly ConnectDeadline _deadline;
        private readonly TimeSpan _thinkingTime;
        private readonly FakeTimeProvider _clock;
        public SlowConfirmer(ConnectDeadline deadline, TimeSpan thinkingTime, FakeTimeProvider clock)
        {
            _deadline = deadline;
            _thinkingTime = thinkingTime;
            _clock = clock;
        }

        public bool? ClockWasSuspendedWhileAsking { get; private set; }

        public async Task<bool> ConfirmReplaceAsync(
            string connectionKey, ServerReplacementContext context, CancellationToken ct)
        {
            ClockWasSuspendedWhileAsking = _deadline.IsSuspended;
            // The person's thinking time passes on the connect's own clock, so the verdict is the
            // suspension's — not whether a loaded machine got through the rest inside the budget.
            _clock.Advance(_thinkingTime);
            await Task.Yield();
            return true;
        }
    }

    [Fact]
    public async Task ConfirmDeployment_StopsTheConnectClockWhileThePersonAnswers()
    {
        // The confirmation runs inside the manager's connect budget (120s SSH / 180s WSL), a
        // figure sized for machines. A slow answer failed a healthy daemon with Timeout. Here
        // the person takes three times the whole budget and the connect is still not expired.
        var clock = new FakeTimeProvider();
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(200), clock);
        var confirmer = new SlowConfirmer(deadline, TimeSpan.FromMilliseconds(600), clock);
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            ReplacementConfirmer = confirmer,
            ConnectDeadline = deadline
        };
        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: true);

        var approved = await connection.ConfirmDeploymentAsync(decision, Local, Remote, deadline.Token);

        Assert.True(approved);
        Assert.True(confirmer.ClockWasSuspendedWhileAsking);
        Assert.False(deadline.IsExpired);
        Assert.False(deadline.IsSuspended);
        // The remaining machine budget resumes once the answer is in.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.True(deadline.Token.WaitHandle.WaitOne(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ConfirmDeployment_WithoutAManagedDeadline_StillAsks()
    {
        // A direct ConnectAsync (tests, headless) hands over no deadline; nothing to suspend.
        var confirmer = new RecordingConfirmer(answer: true);
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            ReplacementConfirmer = confirmer
        };
        Assert.Null(connection.ConnectDeadline);
        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: true);

        Assert.True(await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None));
        Assert.Single(confirmer.Calls);
    }

    // --- Verify failure → force restart decision ----------------------------------------

    // The kind is passed as int: BridgeVerifyFailureKind is internal and a public test method
    // cannot name it in its signature.
    [Theory]
    // A closed relay is a dead CHANNEL, not a dead daemon: it is held to the same standard as a
    // timeout now. It returned true on both of these rows, so a dead --attach killed a daemon
    // that was still answering its socket, with no re-probe and nobody asked.
    [InlineData((int)BridgeVerifyFailureKind.ChannelClosed, null, false)]
    [InlineData((int)BridgeVerifyFailureKind.ChannelClosed, true, false)]
    [InlineData((int)BridgeVerifyFailureKind.ChannelClosed, false, true)]
    [InlineData((int)BridgeVerifyFailureKind.Timeout, false, true)]
    [InlineData((int)BridgeVerifyFailureKind.Timeout, true, false)]
    [InlineData((int)BridgeVerifyFailureKind.Timeout, null, false)]
    [InlineData((int)BridgeVerifyFailureKind.Rejected, null, false)]
    [InlineData((int)BridgeVerifyFailureKind.Rejected, false, false)]
    [InlineData((int)BridgeVerifyFailureKind.Unknown, null, false)]
    [InlineData((int)BridgeVerifyFailureKind.Unknown, true, false)]
    [InlineData((int)BridgeVerifyFailureKind.Unknown, false, true)]
    [InlineData((int)BridgeVerifyFailureKind.None, null, false)]
    public void ForceRestart_OnlyWhenTheChannelClosedOrTheSocketIsProvablyGone(
        int kind, bool? socketAlive, bool expected)
    {
        // A timeout is silence, not death — a cold daemon warming its first runspace looks
        // exactly like one. Only a closed channel, or a socket the re-probe proved gone,
        // may trigger the kill-by-PID restart. "Could not tell" keeps the daemon.
        // UNKNOWN is held to the same standard: a daemon answering in a health shape this
        // client does not recognise is an ALIVE daemon holding sessions, and killing it by PID
        // is the loss the confirmation gate exists to prevent. It is routed through the
        // confirmer instead (see UnknownReply_WithoutAConfirmer_LeavesTheDaemonRunning).
        Assert.Equal(expected,
            RemoteConnectionBase.ShouldForceRestartAfterVerifyFailure(
                (BridgeVerifyFailureKind)kind, socketAlive));
    }

    [Theory]
    [InlineData((int)BridgeVerifyFailureKind.Timeout, 0, true)]
    [InlineData((int)BridgeVerifyFailureKind.Timeout, 1, true)]
    [InlineData((int)BridgeVerifyFailureKind.Timeout, 2, false)]
    [InlineData((int)BridgeVerifyFailureKind.ChannelClosed, 0, false)]
    [InlineData((int)BridgeVerifyFailureKind.Rejected, 0, false)]
    [InlineData((int)BridgeVerifyFailureKind.Rejected, 1, false)]
    [InlineData((int)BridgeVerifyFailureKind.Unknown, 0, false)]
    [InlineData((int)BridgeVerifyFailureKind.None, 0, false)]
    public void RetryVerifyInPlace_OnlyOnSilence_AndOnlyABoundedNumberOfTimes(
        int kind, int retriesUsed, bool expected)
    {
        Assert.Equal(2, RemoteConnectionBase.MaxVerifyRetriesOnSilence);
        Assert.Equal(expected,
            RemoteConnectionBase.ShouldRetryVerifyInPlace((BridgeVerifyFailureKind)kind, retriesUsed));
    }

    // --- Verify against a scripted daemon ------------------------------------------------

    /// <summary>
    /// A SessionBridge whose remote end is a script: every request the bridge writes is answered
    /// by <c>respond(requestNumber, request)</c> — null means stay silent. The caller owns the
    /// connection; WireBridge starts the read loop.
    /// </summary>
    // A scripted reply is written synchronously but READ by the bridge's loop on the thread pool,
    // so a deadline that is meant to see an answer must outlast a pool stall: at 200ms these
    // tests saw one extra verify in about one run in three, alone and idle, whenever xUnit started
    // its classes at once — and 10s failed the same way under full-suite load. Where the daemon
    // answers, the budget never elapses and costs nothing, so it is the hang bound. Only a test
    // that needs silence to time out pays its budget, once.
    private static readonly int AnsweredBudgetMs = (int)TestTimeouts.Hang.TotalMilliseconds;
    private const int SilenceBudgetMs = 1_500;

    private sealed class ScriptedDaemon : IDisposable
    {
        private readonly Channel<string> _inbound = Channel.CreateUnbounded<string>();
        private int _requests;

        public ScriptedDaemon(Func<int, JsonRpcRequest, string?> respond)
        {
            Bridge = new SessionBridge(
                async ct => (string?)await _inbound.Reader.ReadAsync(ct),
                (line, _) =>
                {
                    var request = JsonRpcProtocol.TryParseRequest(line);
                    if (request is { Id: not null })
                    {
                        var reply = respond(Interlocked.Increment(ref _requests), request);
                        if (reply is not null) _inbound.Writer.TryWrite(reply);
                    }
                    return Task.CompletedTask;
                },
                "scripted");
        }

        public SessionBridge Bridge { get; }
        public int Requests => Volatile.Read(ref _requests);

        public void Dispose() => Bridge.Dispose();
    }

    private static string Reply(JsonRpcRequest request, object result) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (long)request.Id!, result });

    private static WorkspaceConnection ConnectionWith(ScriptedDaemon daemon, int? verifyTimeoutMs = null)
    {
        var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            VerifyTimeoutOverrideMs = verifyTimeoutMs
        };
        connection.WireBridge(daemon.Bridge);
        return connection;
    }

    [Fact]
    public async Task Verify_StatusOk_Passes()
    {
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { status = "ok" }));
        using var connection = ConnectionWith(daemon);

        await connection.VerifyBridgeAliveAsync(CancellationToken.None);

        Assert.Equal(BridgeVerifyFailureKind.None, connection.LastVerifyFailureKind);
    }

    /// <summary>
    /// What <c>client.supersede</c> and a pane's takeover name after a drop. Read through the interface, as they do:
    /// its default is null, and a remote connection answered with it, so a WSL or SSH host was never told.
    /// </summary>
    [Fact]
    public async Task AVerifiedRemoteConnection_KnowsTheIdItsHostGaveIt()
    {
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { status = "ok", clientId = "client-7" }));
        using var connection = ConnectionWith(daemon);

        await connection.VerifyBridgeAliveAsync(CancellationToken.None);

        Assert.Equal("client-7", ((ISessionBridge)connection).ClientId);
    }

    [Fact]
    public async Task Verify_HealthReplyWithoutStatus_IsUnknown_NotAPass()
    {
        // The regression: `Result.GetProperty("status")` threw out of the verify with the kind
        // still None — and None is what a PASSED verify reports — so the caller's restart
        // decision took the "leave it running" branch for a daemon it cannot talk to.
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { }));
        using var connection = ConnectionWith(daemon);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeAliveAsync(CancellationToken.None));

        Assert.Contains("no status", ex.Message);
        Assert.Equal(BridgeVerifyFailureKind.Unknown, connection.LastVerifyFailureKind);
        // ...and Unknown is not None, which is what makes the decision reachable at all. It does
        // not itself authorise the kill: only a socket proven gone does that unaided.
        Assert.False(RemoteConnectionBase.ShouldForceRestartAfterVerifyFailure(
            connection.LastVerifyFailureKind, socketAlive: null));
        Assert.True(RemoteConnectionBase.ShouldForceRestartAfterVerifyFailure(
            connection.LastVerifyFailureKind, socketAlive: false));
    }

    [Fact]
    public async Task Verify_NonObjectResult_IsUnknown()
    {
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, "ok"));
        using var connection = ConnectionWith(daemon);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeAliveAsync(CancellationToken.None));

        Assert.Equal(BridgeVerifyFailureKind.Unknown, connection.LastVerifyFailureKind);
    }

    [Fact]
    public async Task Verify_NotReadyStatus_IsRejected_NotUnknown()
    {
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { status = "starting", reason = "warming" }));
        using var connection = ConnectionWith(daemon);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeAliveAsync(CancellationToken.None));

        Assert.Contains("warming", ex.Message);
        Assert.Equal(BridgeVerifyFailureKind.Rejected, connection.LastVerifyFailureKind);
    }

    [Fact]
    public async Task VerifyWithRetry_SilenceThenAnswer_VerifiesWithoutRestarting()
    {
        // A cold daemon that misses the first verify budget and answers the second. Before, the
        // initial connect failed hard here: the manager's backoff only covers a connection that
        // has already reached Connected. (The socket re-probe has no SSH client to run on and
        // reports "could not tell", which correctly does not restart.)
        using var daemon = new ScriptedDaemon((n, req) => n == 1 ? null : Reply(req, new { status = "ok" }));
        using var connection = ConnectionWith(daemon, verifyTimeoutMs: SilenceBudgetMs);

        var restartReason = await connection.VerifyBridgeWithRetryAsync(CancellationToken.None);

        Assert.Null(restartReason);
        Assert.Equal(2, daemon.Requests);
        Assert.Equal(BridgeVerifyFailureKind.None, connection.LastVerifyFailureKind);
    }

    [Fact]
    public async Task VerifyWithRetry_SilentPastEveryRetry_ThrowsAndLeavesTheDaemonRunning()
    {
        using var daemon = new ScriptedDaemon((_, _) => null);
        using var connection = ConnectionWith(daemon, verifyTimeoutMs: 150);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Contains("timed out", ex.Message);
        Assert.Equal(1 + RemoteConnectionBase.MaxVerifyRetriesOnSilence, daemon.Requests);
        Assert.Equal(BridgeVerifyFailureKind.Timeout, connection.LastVerifyFailureKind);
    }

    [Fact]
    public async Task VerifyWithRetry_AnAnsweringDaemon_IsNotRetried()
    {
        // Rejected is a definite answer. Asking again would only delay reporting it.
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { status = "starting" }));
        using var connection = ConnectionWith(daemon, verifyTimeoutMs: AnsweredBudgetMs);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Equal(1, daemon.Requests);
    }

    [Fact]
    public async Task VerifyWithRetry_UnknownReply_WithoutAConfirmer_LeavesTheDaemonRunning()
    {
        // The regression this replaces: an Unknown verify force-restarted the daemon by PID with
        // nobody asked. An older build's health reply lacking `status` is an ALIVE daemon holding
        // PTY sessions and agent chats — killing it is exactly the loss the confirmation gate
        // exists to prevent. With no confirmer wired the answer is no, and the failure surfaces.
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { }));
        using var connection = ConnectionWith(daemon, verifyTimeoutMs: AnsweredBudgetMs);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Equal(1, daemon.Requests);
        Assert.Equal(BridgeVerifyFailureKind.Unknown, connection.LastVerifyFailureKind);
    }

    [Fact]
    public async Task VerifyWithRetry_UnknownReply_AsksAndRestartsWhenApproved()
    {
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { }));
        using var connection = ConnectionWith(daemon, verifyTimeoutMs: AnsweredBudgetMs);
        var confirmer = new RecordingConfirmer(answer: true);
        connection.ReplacementConfirmer = confirmer;

        var restartReason = await connection.VerifyBridgeWithRetryAsync(CancellationToken.None);

        Assert.NotNull(restartReason);
        Assert.Equal(1, daemon.Requests);
        Assert.Equal(connection.ConnectionKey, Assert.Single(confirmer.Calls).Key);
    }

    [Fact]
    public void ForceRestartDefault_IsRefuse_NotAllow()
    {
        // Nothing in production assigned a confirmer, so the whole ask-first path was dead and
        // every hash mismatch redeployed silently. The default must be the safe answer.
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" });
        Assert.IsType<RefuseServerReplacement>(connection.ReplacementConfirmer);
    }

    [Theory]
    [InlineData("RUNNING", true)]
    [InlineData("RUNNING\n", true)]
    [InlineData("some banner\nSTOPPED", false)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("garbage", null)]
    [InlineData("UNKNOWN", null)]
    public void ParseSocketLiveness_ReadsTheLastLine_UnknownOnAnythingElse(string? output, bool? expected)
    {
        Assert.Equal(expected, RemoteConnectionBase.ParseSocketLiveness(output));
    }

    [Fact]
    public void SocketLivenessProbe_ObservesWithoutMutating()
    {
        // The probe used to reuse the bootstrap's stale-socket CLEANUP, which removes the socket
        // when only the .pid file is missing. A live daemon with a lost pid file was therefore
        // reported STOPPED by a probe that had just deleted the evidence, restarted, and left the
        // original running as a second orphaned daemon. A probe may not decide its own answer.
        var script = RemoteConnectionBase.SocketLivenessScriptForTest;

        Assert.DoesNotContain("rm -f", script);
        Assert.Contains("UNKNOWN", script);
        // ...and the cleanup script itself is unchanged, since the bootstrap still wants it.
        Assert.Contains("rm -f", RemoteConnectionBase.RemoteStaleSocketCleanupScript);
    }

    // --- A dead relay is not a dead daemon ----------------------------------------------

    private sealed class ScriptedConfirmer : IServerReplacementConfirmer
    {
        private readonly Func<int, ServerReplacementContext, bool> _answer;
        public ScriptedConfirmer(Func<int, ServerReplacementContext, bool> answer) => _answer = answer;

        public List<(string Key, ServerReplacementContext Context)> Calls { get; } = new();

        public Task<bool> ConfirmReplaceAsync(
            string connectionKey, ServerReplacementContext context, CancellationToken ct)
        {
            Calls.Add((connectionKey, context));
            return Task.FromResult(_answer(Calls.Count, context));
        }
    }

    /// <summary>
    /// A transport with no host behind it: the socket probe and the re-attach are whatever the
    /// test says they are. Nothing else can drive the ChannelClosed branch, because a real
    /// connection's probe needs a live SSH client / distro to answer from.
    /// </summary>
    private sealed class FakeRemoteConnection : RemoteConnectionBase
    {
        private readonly bool? _socketAlive;
        private readonly Func<FakeRemoteConnection, bool> _reattach;

        public FakeRemoteConnection(bool? socketAlive, Func<FakeRemoteConnection, bool> reattach)
        {
            _socketAlive = socketAlive;
            _reattach = reattach;
            SuccessorGrace = TimeSpan.FromMilliseconds(1);
        }

        /// <summary>What each probe answers, by its number from 1; null uses the fixed answer.</summary>
        public Func<int, bool?>? SocketAt { get; init; }

        public int ProbeCount { get; private set; }
        public int ReattachCount { get; private set; }
        public List<string> Log { get; } = new();

        public override string Host => "fakehost";
        public override void Dispose() => TeardownBridge();

        protected override bool IsConnected => true;
        protected override string NotConnectedMessage => "not connected";
        protected override int BridgeVerifyTimeoutMs => 200;
        protected override string WatchdogDeadReason => "dead";
        protected override string BridgeExitedImmediatelyMessage => "Bridge --attach exited immediately";
        protected override void LogBridge(string message) => Log.Add(message);
        protected override Exception BridgeVerifyFailure(string message)
            => new InvalidOperationException(message);
        protected override bool OnDisconnecting(TransportDisconnectedEventArgs e) => false;

        protected override Task<bool?> ProbeSocketAliveAsync(CancellationToken ct)
        {
            ProbeCount++;
            return Task.FromResult(SocketAt is { } at ? at(ProbeCount) : _socketAlive);
        }

        protected override Task<bool> TryReattachBridgeAsync(CancellationToken ct)
        {
            ReattachCount++;
            return Task.FromResult(_reattach(this));
        }

        /// <summary>Adopts a scripted daemon as this connection's bridge, as a real re-attach would.</summary>
        public void Adopt(ScriptedDaemon daemon) => WireBridge(daemon.Bridge);
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_WithALiveSocket_ReattachesInsteadOfKilling()
    {
        // The defect: ChannelClosed force-restarted unconditionally. The relay dying says nothing
        // about the daemon — and here the socket answers, so the daemon is alive and holding every
        // PTY session and agent chat it was serving. A new pipe fixes a broken pipe; a kill by PID
        // ends the work in order to fix the channel.
        using var daemon = new ScriptedDaemon((_, req) => Reply(req, new { status = "ok" }));
        var confirmer = new RecordingConfirmer(answer: true);
        using var connection = new FakeRemoteConnection(
            socketAlive: true,
            reattach: c => { c.Adopt(daemon); return true; })
        {
            ReplacementConfirmer = confirmer,
            VerifyTimeoutOverrideMs = AnsweredBudgetMs,
        };

        var restartReason = await connection.VerifyBridgeWithRetryAsync(CancellationToken.None);

        Assert.Null(restartReason);
        Assert.Equal(1, connection.ReattachCount);
        Assert.Empty(confirmer.Calls); // nothing destructive was contemplated, so nothing was asked
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_WithTheSocketGone_RestartsWithoutAsking()
    {
        // The one case the old unconditional restart was right about: no relay AND no socket. The
        // daemon is dead, nothing it held survives either way, and there is nobody to ask about.
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = new FakeRemoteConnection(
            socketAlive: false, reattach: _ => throw new InvalidOperationException("must not re-attach"))
        {
            ReplacementConfirmer = confirmer
        };

        var restartReason = await connection.VerifyBridgeWithRetryAsync(CancellationToken.None);

        Assert.NotNull(restartReason);
        Assert.Equal(0, connection.ReattachCount);
        Assert.Empty(confirmer.Calls);
        Assert.Equal(2, connection.ProbeCount); // the re-probe ChannelClosed used to skip, and the wait for a successor
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_WhileTheDaemonIsReplaced_AttachesToItsSuccessor()
    {
        // A live upgrade: the old daemon dropped the attach and removed its socket; the new one binds the
        // same path a moment later with every terminal. A restart would kill it by its pid file.
        using var successor = new ScriptedDaemon((_, req) => Reply(req, new { status = "ok" }));
        var confirmer = new RecordingConfirmer(answer: true);
        using var connection = new FakeRemoteConnection(
            socketAlive: false, reattach: c => { c.Adopt(successor); return true; })
        {
            ReplacementConfirmer = confirmer,
            SuccessorGrace = TimeSpan.FromSeconds(30),
            VerifyTimeoutOverrideMs = AnsweredBudgetMs,
            SocketAt = probe => probe switch { 1 => false, 2 => null, _ => true },
        };

        Assert.Null(await connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Equal(3, connection.ProbeCount);
        Assert.Equal(1, connection.ReattachCount);
        Assert.Empty(confirmer.Calls);
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_GoneThenAFailedProbe_StillRestarts()
    {
        // The socket was seen gone; the re-probes while waiting for a successor then fail (null). A
        // failed probe proves nothing, so the "gone" stands: the verdict used to be the LAST probe's
        // answer, and a null there read as "unverified" and kept a dead daemon from its restart.
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = new FakeRemoteConnection(
            socketAlive: false, reattach: _ => throw new InvalidOperationException("must not re-attach"))
        {
            ReplacementConfirmer = confirmer,
            SocketAt = probe => probe == 1 ? false : null,
        };

        var restartReason = await connection.VerifyBridgeWithRetryAsync(CancellationToken.None);

        Assert.NotNull(restartReason);
        Assert.Equal(0, connection.ReattachCount);
        Assert.Empty(confirmer.Calls);
        Assert.Equal(2, connection.ProbeCount);
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_UnreattachableLiveDaemon_AsksBeforeKilling()
    {
        // Re-attach exhausted with the daemon still answering its socket. Killing it is now a
        // question — its own question, so a cached "yes, upgrade the build" cannot answer it —
        // and the default confirmer's "no" leaves the daemon and its sessions alone.
        var confirmer = new ScriptedConfirmer((_, _) => false);
        using var connection = new FakeRemoteConnection(socketAlive: true, reattach: _ => false)
        {
            ReplacementConfirmer = confirmer
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        var call = Assert.Single(confirmer.Calls);
        Assert.Equal(ServerReplacementQuestion.UnreachableRelay, call.Context.Question);
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_ApprovedKill_ReportsARestart()
    {
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = new FakeRemoteConnection(socketAlive: true, reattach: _ => false)
        {
            ReplacementConfirmer = confirmer
        };

        Assert.NotNull(await connection.VerifyBridgeWithRetryAsync(CancellationToken.None));
        Assert.Single(confirmer.Calls);
    }

    [Fact]
    public async Task VerifyWithRetry_ChannelClosed_ReattachIsBounded_ThenAsks()
    {
        // A relay that dies again on every fresh channel is not a transient. Retrying forever
        // would hang the connect; the bound turns it into the one question a person can answer.
        var confirmer = new ScriptedConfirmer((_, _) => false);
        using var connection = new FakeRemoteConnection(socketAlive: true, reattach: _ => true)
        {
            ReplacementConfirmer = confirmer
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Equal(RemoteConnectionBase.MaxRelayReattachAttempts, connection.ReattachCount);
        Assert.Single(confirmer.Calls);
    }

    // --- Attach-only: restarts nothing, asks nobody ---------------------------------------

    [Fact]
    public async Task VerifyWithRetry_AttachOnly_UnreattachableLiveDaemon_FailsWithoutAsking()
    {
        // The full connect asks whether to kill this daemon. The web host's attach-only connect never may.
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = new FakeRemoteConnection(socketAlive: true, reattach: _ => false)
        {
            ReplacementConfirmer = confirmer,
            ConnectPolicy = RemoteConnectPolicy.AttachOnly,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Empty(confirmer.Calls);
    }

    [Fact]
    public async Task VerifyWithRetry_AttachOnly_TheDaemonIsGone_IsNotRunning_NotARestart()
    {
        // A full connect restarts a daemon proved dead. Attach-only reports the host as not running.
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = new FakeRemoteConnection(
            socketAlive: false, reattach: _ => throw new InvalidOperationException("must not re-attach"))
        {
            ReplacementConfirmer = confirmer,
            ConnectPolicy = RemoteConnectPolicy.AttachOnly,
        };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => connection.VerifyBridgeWithRetryAsync(CancellationToken.None));

        Assert.Equal(ConnectionFailureReason.DaemonNotRunning, ex.Reason);
        Assert.Empty(confirmer.Calls);
    }

    // --- The approval is checked against the host it was asked about ---------------------

    private static DeploymentDecision Serving(string? remoteHash = Remote) =>
        ServerDeployment.Evaluate(Embedded, Local, remoteHash, socketRunning: true);

    private static WorkspaceConnection ConnectionWithConfirmer(IServerReplacementConfirmer confirmer)
        => new(new WorkspaceTransportConfig { Hostname = "devbox" }) { ReplacementConfirmer = confirmer };

    [Fact]
    public async Task Revalidate_NothingRunning_NeverReprobes()
    {
        // The fast path must stay one probe: a connect that replaces nothing asked nobody, so
        // there was no human-scale window for the host to change in.
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = ConnectionWithConfirmer(confirmer);
        var decision = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false);

        var result = await connection.ConfirmAndRevalidateDeploymentAsync(
            decision, Embedded, Local, Remote,
            _ => throw new InvalidOperationException("must not re-probe"),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(decision, result!.Value);
        Assert.Empty(confirmer.Calls);
    }

    [Fact]
    public async Task Revalidate_HostUnchanged_SpendsTheApprovalOnce()
    {
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = ConnectionWithConfirmer(confirmer);

        var result = await connection.ConfirmAndRevalidateDeploymentAsync(
            Serving(), Embedded, Local, Remote,
            _ => Task.FromResult(new RemoteConnectionBase.RemoteServerState(Remote, true, true)),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result!.Value.NeedsDeploy);
        Assert.Single(confirmer.Calls);
    }

    [Fact]
    public async Task Revalidate_RemoteBuildChangedWhileAsking_AsksAgainAboutTheNewOne()
    {
        // TOCTOU: the decision was computed before a wait on a PERSON (the confirmer's own budget
        // is 60s and the connect clock is deliberately stopped for it), so another deployer can
        // land a different build in between. The approval was about replacing build X; spending
        // it on build Y is an answer to a question nobody was asked.
        const string OtherRemote = "cccc3333";
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = ConnectionWithConfirmer(confirmer);

        var result = await connection.ConfirmAndRevalidateDeploymentAsync(
            Serving(), Embedded, Local, Remote,
            _ => Task.FromResult(new RemoteConnectionBase.RemoteServerState(OtherRemote, true, true)),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(2, confirmer.Calls.Count);
        Assert.Equal(Remote, confirmer.Calls[0].Context.RemoteVersion);
        // The second question names the build actually running now — which is also what makes it
        // a FRESH question, since the confirmer keys remembered answers on the remote version.
        Assert.Equal(OtherRemote, confirmer.Calls[1].Context.RemoteVersion);
    }

    [Fact]
    public async Task Revalidate_RemoteBuildChanged_AndTheSecondAnswerIsNo_DoesNotDeploy()
    {
        const string OtherRemote = "cccc3333";
        var confirmer = new ScriptedConfirmer((call, _) => call == 1);
        using var connection = ConnectionWithConfirmer(confirmer);

        var result = await connection.ConfirmAndRevalidateDeploymentAsync(
            Serving(), Embedded, Local, Remote,
            _ => Task.FromResult(new RemoteConnectionBase.RemoteServerState(OtherRemote, true, true)),
            CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(2, confirmer.Calls.Count);
    }

    [Fact]
    public async Task Revalidate_HostAlreadyRunsThisBuild_DropsTheApproval()
    {
        // Another window installed exactly what this one was going to install. Restarting a
        // healthy daemon to write bytes that are already there is pure loss.
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = ConnectionWithConfirmer(confirmer);

        var result = await connection.ConfirmAndRevalidateDeploymentAsync(
            Serving(), Embedded, Local, Remote,
            _ => Task.FromResult(new RemoteConnectionBase.RemoteServerState(Local, true, true)),
            CancellationToken.None);

        Assert.Null(result);
        Assert.Single(confirmer.Calls);
    }

    [Fact]
    public async Task Revalidate_DaemonGoneWhileAsking_DeploysAgainstTheNewFacts()
    {
        // The approval was for replacing something that no longer exists. The deploy still has to
        // happen — but against a decision that knows nothing is being destroyed.
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = ConnectionWithConfirmer(confirmer);

        var result = await connection.ConfirmAndRevalidateDeploymentAsync(
            Serving(), Embedded, Local, Remote,
            _ => Task.FromResult(new RemoteConnectionBase.RemoteServerState(Remote, false, false)),
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result!.Value.NeedsDeploy);
        Assert.False(result.Value.ReplacesRunningServer);
        Assert.Single(confirmer.Calls);
    }

    // --- The deploy is decided again once the deploy lock is held -----------------------

    private static Func<CancellationToken, Task<RemoteConnectionBase.RemoteServerState>> HostNow(
        string? remoteHash, bool serving, List<int>? probes = null) =>
        _ =>
        {
            probes?.Add(1);
            return Task.FromResult(new RemoteConnectionBase.RemoteServerState(remoteHash, serving, serving));
        };

    [Fact]
    public async Task UnderLock_AnotherWindowDeployedThisBuildWhileWeWaited_AttachesInsteadOfKillingIt()
    {
        // The defect: the winner of a contended lock acted on the decision it made BEFORE waiting —
        // "daemon down, deploy" — and its deploy began by killing, by pid file, the daemon the
        // other window had just installed and started, every session on it included.
        var confirmer = new RecordingConfirmer(answer: true);
        using var connection = ConnectionWithConfirmer(confirmer);
        var beforeTheLock = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false);
        var probes = new List<int>();

        var result = await connection.RevalidateUnderDeployLockAsync(
            beforeTheLock, Embedded, Local, HostNow(Local, serving: true, probes), CancellationToken.None);

        Assert.Null(result);
        Assert.Single(probes);
        Assert.Empty(confirmer.Calls);
    }

    [Fact]
    public async Task UnderLock_HostUnchanged_KeepsTheDecision_WithoutAskingAnyone()
    {
        var confirmer = new RecordingConfirmer(answer: false);
        using var connection = ConnectionWithConfirmer(confirmer);
        var beforeTheLock = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false);

        var result = await connection.RevalidateUnderDeployLockAsync(
            beforeTheLock, Embedded, Local, HostNow(Remote, serving: false), CancellationToken.None);

        Assert.Equal(beforeTheLock, result);
        Assert.Empty(confirmer.Calls);
    }

    [Fact]
    public async Task UnderLock_AnotherWindowStartedADifferentBuild_IsAQuestion_NotAKill()
    {
        // Nothing was serving when this connect decided, so nobody was asked. Something is serving
        // now: replacing it ends its sessions, and that needs the same consent as any other kill.
        const string OtherRemote = "cccc3333";
        var confirmer = new ScriptedConfirmer((_, _) => false);
        using var connection = ConnectionWithConfirmer(confirmer);
        var beforeTheLock = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false);

        var result = await connection.RevalidateUnderDeployLockAsync(
            beforeTheLock, Embedded, Local, HostNow(OtherRemote, serving: true), CancellationToken.None);

        Assert.Null(result);
        var call = Assert.Single(confirmer.Calls);
        Assert.Equal(OtherRemote, call.Context.RemoteVersion);
    }

    [Fact]
    public async Task UnderLock_AnApprovalStillAboutTheRunningBuild_IsNotAskedTwice()
    {
        var confirmer = new ScriptedConfirmer((_, _) => true);
        using var connection = ConnectionWithConfirmer(confirmer);
        var approved = await connection.ConfirmAndRevalidateDeploymentAsync(
            Serving(), Embedded, Local, Remote, HostNow(Remote, serving: true), CancellationToken.None);

        var result = await connection.RevalidateUnderDeployLockAsync(
            approved!.Value, Embedded, Local, HostNow(Remote, serving: true), CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(result!.Value.NeedsDeploy);
        Assert.Single(confirmer.Calls);
    }

    [Fact]
    public async Task UnderLock_ACancelledReprobe_Propagates()
    {
        using var connection = ConnectionWithConfirmer(new RecordingConfirmer(answer: true));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connection.RevalidateUnderDeployLockAsync(
                ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false),
                Embedded, Local,
                c => Task.FromCanceled<RemoteConnectionBase.RemoteServerState>(c),
                cts.Token));
    }

    // --- Prompt identity ----------------------------------------------------------------

    [Fact]
    public void SshConnectionKey_CarriesThePort_SoTwoDaemonsOnOneHostAreNotOneQuestion()
    {
        // The manager keys connections on user@host:port; the confirmer was asked about
        // user@host. Two SSH targets that differ only by port share a daemon-killing approval
        // and a dialog that cannot say which of them it means.
        using var a = new WorkspaceConnection(
            new WorkspaceTransportConfig { Hostname = "devbox", Username = "me", Port = 2232 });
        using var b = new WorkspaceConnection(
            new WorkspaceTransportConfig { Hostname = "devbox", Username = "me", Port = 2223 });

        Assert.Equal("me@devbox:2232", a.ConnectionKey);
        Assert.NotEqual(a.ConnectionKey, b.ConnectionKey);
        Assert.Equal(a.Host, b.Host); // the DISPLAY name is unchanged; only the identity gained the port
    }

    [Fact]
    public void WslConnectionKey_StaysTheDistro()
    {
        // WSL has no port, and its key is what the manager registers it under.
        using var connection = new WslConnection(new WslTransportConfig { Distro = "Ubuntu" });
        Assert.Equal("WSL:Ubuntu", connection.ConnectionKey);
    }

    // --- The probe observes; it does not kill -------------------------------------------

    [Fact]
    public void BootstrapProbe_ReportsALiveDaemonInsteadOfKillingIt()
    {
        // `if ! [ -S "$SOCK" ] && kill -0 "$_PID"; then kill "$_PID"; fi` killed a process the
        // same line had just proved ALIVE — inside the PROBE, before Evaluate ran, so no
        // confirmation could ever apply to it. A /tmp cleaner removing the socket of a healthy
        // daemon serving another GUI was enough to have that daemon killed on sight.
        var script = RemoteConnectionBase.RemoteSocketStateScript;

        Assert.DoesNotContain("kill \"$_PID\"", script);
        Assert.Contains("SOCKET=ORPHANED", script);
        Assert.Contains("SOCKET=RUNNING", script);
        Assert.Contains("SOCKET=STOPPED", script);
    }

    [Fact]
    public void StaleSocketCleanup_LeavesASocketWhoseOwnerCannotBeIdentified()
    {
        // It removed the socket when the .pid file was merely MISSING. A live daemon that lost
        // its pid file then had its only endpoint deleted by a bootstrap that had proved nothing:
        // still running, still holding every session, unreachable by anyone. Removing state is
        // sound only on evidence the owner is gone, and "no pid file" is the absence of evidence.
        var script = RemoteConnectionBase.RemoteStaleSocketCleanupScript;

        Assert.DoesNotContain("[ -z \"$_PID\" ]", script);
        // Every rm is still guarded by a pid that is KNOWN and either dead or someone else's.
        Assert.Contains("[ -n \"$_PID\" ] && ! kill -0 \"$_PID\"", script);
    }

    [Fact]
    public void StaleSocketCleanup_AnUnreadableCmdline_IsNotEvidenceOfPidReuse()
    {
        // The PID-reuse clause removed the socket whenever grep on /proc/$_PID/cmdline FAILED,
        // and grep fails on a file it cannot read exactly as on one that does not match: on a host
        // with no /proc (macOS) or hidepid, every connect deleted the LIVE daemon's socket. Only a
        // readable cmdline that names something else is evidence — the liveness probe's own rule.
        var clauses = RemoteConnectionBase.RemoteStaleSocketCleanupScript
            .Split("; fi", StringSplitOptions.RemoveEmptyEntries)
            .Where(c => c.Contains("rm -f \"$SOCK\"", StringComparison.Ordinal)
                        && c.Contains("/proc/", StringComparison.Ordinal))
            .ToList();

        var reuse = Assert.Single(clauses);
        var readable = reuse.IndexOf("[ -r \"/proc/$_PID/cmdline\" ]", StringComparison.Ordinal);
        var grep = reuse.IndexOf("! grep -q", StringComparison.Ordinal);
        Assert.True(readable >= 0 && readable < grep, reuse);
        Assert.Contains("[ -r \"/proc/$_PID/cmdline\" ] &&", RemoteConnectionBase.SocketLivenessScriptForTest);
    }

    [Fact]
    public void SocketLivenessProbe_CallsALiveSocketlessDaemonUnknown_NotStopped()
    {
        // STOPPED is the only answer that authorises a kill by PID unaided. A daemon whose socket
        // was removed underneath it is unreachable, not gone — reported UNKNOWN so the caller asks.
        var script = RemoteConnectionBase.SocketLivenessScriptForTest;

        Assert.Contains("kill -0 \"$_PID\"", script);
        Assert.Contains("UNKNOWN", script);
        Assert.DoesNotContain("rm -f", script);
    }

    // --- The probe must survive a pkill aimed at the daemon ------------------------------

    [Fact]
    public void ProbeScript_DoesNotCarryTheDaemonsNameInItsOwnCommandLine()
    {
        // `pkill -f` matches the whole COMMAND LINE, and a probe handed to `sh -c` carries its
        // entire script there. Spelled out, "BeagleTerm.SessionServer.dll" made the probe a match
        // for `pkill -f BeagleTerm.SessionServer` — which the E2E suite's daemon reset runs, and
        // which any person clearing a stuck daemon would run. Measured in WSL: the probe is
        // matched, killed, and wsl.exe reports the signal as the exit status, producing
        // "WSL command failed (exit 15): (no output)" — a whole connect lost to a kill aimed at
        // something else. Assembling the names from parts makes the probe unmatchable.
        foreach (var script in new[] { WslConnection.ProbeScript, WorkspaceConnection.ProbeScript })
        {
            Assert.DoesNotContain("BeagleTerm.SessionServer", script);
            Assert.Contains("$_DLL", script);
            Assert.Contains("$_SRV", script);
        }
    }

    [Fact]
    public void ProbeScript_IgnoresTermAndAlwaysReportsItsOwnExitStatus()
    {
        // Belt and braces for the same failure: the name is only one pattern someone might pkill
        // on. A read-only observation should not die from a stray TERM, and its answer is the
        // report it printed — not the status of whichever `if` happened to run last.
        foreach (var script in new[] { WslConnection.ProbeScript, WorkspaceConnection.ProbeScript })
        {
            Assert.StartsWith("trap '' TERM;", script);
            Assert.EndsWith("; exit 0", script);
        }
    }

    // --- Reading the version the host actually recorded ----------------------------------

    [Fact]
    public void WslProbe_ReadsAnFdOnlyDeployment()
    {
        // A framework-dependent deploy writes `.version-fd` and no `.version`, so VERSION_SC is
        // MISSING and the recorded hash lives entirely in VERSION_FD. Reading it as null here is
        // what makes every connect redeploy a host that is already up to date, at ~10s a time.
        // (The FD-vs-SC choice itself belongs to ServerDeployment.SelectEmbeddedServer and is not
        // re-decided here — this only pins that the value is parsed out of the report.)
        var probe = WslConnection.ParseProbeResult(
            "DOTNET_VERSION=10.0.111\nDOTNET_PATH=/usr/bin/dotnet\nSHELL=/bin/bash\n" +
            "VERSION_SC=MISSING\nVERSION_FD=8e59e920935ce266\nBINARY=EXISTS\nSOCKET=RUNNING\n");

        Assert.Null(probe.VersionSc);
        Assert.Equal("8e59e920935ce266", probe.VersionFd);

        var useFd = ServerDeployment.IsDotNetCompatible(probe.DotnetVersion);
        Assert.True(useFd);
        var decision = ServerDeployment.Evaluate(
            Embedded, localHash: "8e59e920935ce266",
            remoteHash: useFd ? probe.VersionFd : probe.VersionSc,
            probe.SocketRunning, probe.DaemonProcessAlive);
        Assert.True(decision.IsNoOp);
    }

    [Fact]
    public void SshProbe_ReadsAnFdOnlyDeployment()
    {
        var probe = WorkspaceConnection.ParseSshProbeResult(
            "ARCH=x86_64\nDOTNET_PATH=/usr/bin/dotnet\nDOTNET_VERSION=10.0.111\nHOME=/home/u\n" +
            "VERSION_SC=MISSING\nVERSION_FD=8e59e920935ce266\nBINARY=EXISTS\nSOCKET=RUNNING\n");

        Assert.Null(probe.VersionSc);
        Assert.Equal("8e59e920935ce266", probe.VersionFd);
        Assert.True(probe.SocketRunning);
    }

    [Theory]
    [InlineData("RUNNING", true, true)]
    [InlineData("ORPHANED", false, true)]
    [InlineData("STOPPED", false, false)]
    public void Probe_SeparatesAnAttachableSocketFromALiveProcess(
        string socket, bool expectedSocketRunning, bool expectedProcessAlive)
    {
        // ORPHANED is the state the probe used to resolve by killing: a daemon whose socket is
        // gone but whose process is alive. It is not attachable (socketRunning false) and it is
        // not free to replace (daemonProcessAlive true).
        var wsl = WslConnection.ParseProbeResult(
            $"DOTNET_VERSION=10.0.111\nVERSION_FD=abc\nBINARY=EXISTS\nSOCKET={socket}\n");
        var ssh = WorkspaceConnection.ParseSshProbeResult(
            $"ARCH=x86_64\nDOTNET_VERSION=10.0.111\nVERSION_FD=abc\nBINARY=EXISTS\nSOCKET={socket}\n");

        Assert.Equal(expectedSocketRunning, wsl.SocketRunning);
        Assert.Equal(expectedProcessAlive, wsl.DaemonProcessAlive);
        Assert.Equal(expectedSocketRunning, ssh.SocketRunning);
        Assert.Equal(expectedProcessAlive, ssh.DaemonProcessAlive);
    }

    // --- Cross-process deploy arbitration ------------------------------------------------

    [Fact]
    public void DeployLock_IsAtomic_Bounded_AndOutsideTheDirectoryItProtects()
    {
        // Two GUI processes (dev backend + installed app) share a host and had nothing to
        // arbitrate with: one could rm -rf the server directory while the other extracted into
        // it. mkdir is the POSIX atomic test-and-set — `[ -e ]` then `touch` has a window between
        // the two — and the lock lives in $HOME because the WSL deploy rm -rf's the server
        // directory, which would delete a lock kept inside it mid-hold.
        var script = RemoteConnectionBase.AcquireDeployLockScript(
            new DeployLockOwner("tok", "box", 1, 1), RemoteConnectionBase.DeployLockWaitSeconds);

        Assert.Contains("mkdir \"$_LOCK\"", script);
        Assert.Contains("$HOME/.beagle-term.deploy.lock", RemoteConnectionBase.DeployLockPathScript);
        Assert.DoesNotContain(".beagle-term/", RemoteConnectionBase.DeployLockPathScript);
        // A crashed deployer must not wedge the host forever, and a live one must not be robbed.
        Assert.Contains(RemoteConnectionBase.DeployLockStaleSeconds.ToString(), script);
        Assert.Equal(300, RemoteConnectionBase.DeployLockStaleSeconds);
    }

    [Fact]
    public void DeployLock_MtimeRead_IsPortableAcrossGnuAndBsdStat_AndNeverGuessesWhenNeitherAnswers()
    {
        // `stat -c %Y` is GNU coreutils syntax; a BSD-style remote (macOS is among the RIDs this
        // repo publishes for) has no -c and only understands `stat -f %m`. Without a fallback,
        // `_ts` stayed empty on every BSD host, the stale branch never fired, and a crashed
        // deployer's lock was never reclaimed — every later contender waited out the full bound
        // and reported BUSY forever.
        var script = RemoteConnectionBase.AcquireDeployLockScript(
            new DeployLockOwner("tok", "box", 1, 1), RemoteConnectionBase.DeployLockWaitSeconds);

        Assert.Contains("stat -c %Y", script);
        Assert.Contains("stat -f %m", script);

        // Both forms must feed the SAME variable, in a GNU-first, BSD-fallback chain, both with
        // stderr suppressed — never two independent reads that could disagree.
        Assert.Contains("_ts=$(stat -c %Y \"$_LOCK\" 2>/dev/null || stat -f %m \"$_LOCK\" 2>/dev/null || echo \"\")", script);

        // If NEITHER form answers, the fallback chain's last resort is the empty string — today's
        // conservative behaviour preserved: "cannot tell" must never be read as "stale", because
        // waiting out the bound is safe and stealing a live lock is not.
        Assert.Contains("|| echo \"\")", script);
    }

    [Theory]
    [InlineData("DEPLOY_LOCK=HELD", true)]
    [InlineData("some banner\nDEPLOY_LOCK=HELD", true)]
    [InlineData("DEPLOY_LOCK=BUSY", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void DeployLock_OnlyAnExplicitHeldCounts(string? output, bool expected)
    {
        // Anything ambiguous is "not held": deploying as though a lock were held when it might not
        // be is the corruption the lock exists to prevent.
        Assert.Equal(expected, RemoteConnectionBase.ParseDeployLockAcquired(output));
    }

    // --- Send guards never throw synchronously ------------------------------------------

    [Fact]
    public void SendNotificationAsync_WhenDisconnected_ReturnsFaultedTaskInsteadOfThrowing()
    {
        // `_ = SendNotificationAsync(...)` in WorkspacePtyTransport.Dispose cannot catch a
        // synchronous throw; it aborted Dispose before the exit TCS / pipe / write stream were
        // released and the owning PtySession stayed "running" forever.
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" });

        Task? task = null;
        var thrown = Record.Exception(() => { task = connection.SendNotificationAsync("session.detach"); });

        Assert.Null(thrown);
        Assert.NotNull(task);
        Assert.True(task!.IsFaulted);
        Assert.IsType<InvalidOperationException>(task.Exception!.InnerException);
    }

    [Fact]
    public void SendRequestAsync_WhenDisconnected_ReturnsFaultedTaskInsteadOfThrowing()
    {
        using var connection = new WslConnection(new WslTransportConfig { Distro = "Ubuntu" });

        Task? task = null;
        var thrown = Record.Exception(() => { task = connection.SendRequestAsync("session.close"); });

        Assert.Null(thrown);
        Assert.NotNull(task);
        Assert.True(task!.IsFaulted);
        Assert.IsType<InvalidOperationException>(task.Exception!.InnerException);
    }

    [Fact]
    public async Task SendGuards_AwaitingCallerStillSeesTheException()
    {
        // The faulted task preserves the contract for every caller that awaits.
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.SendNotificationAsync("x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.SendRequestAsync("x"));
    }
}
