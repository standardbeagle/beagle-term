using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A replace-the-server question nobody answered is not the user declining it. It used to be:
/// the 60s budget ran out, ConfirmReplaceAsync returned false, the connect logged "Deploy declined
/// by user" and attached to the running daemon — an OLDER build the user never chose and was
/// never told about (installed 6078e415 on dev's 37716594, where /claude then failed). The answer
/// now carries who decided, and a connection that kept an older server records it so its manager
/// can report it with a replace action.
/// </summary>
public class OlderServerNoticeTests
{
    private const string Local = "6078e415aaaa";
    private const string Remote = "37716594bbbb";

    private sealed class RecordingTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public List<JsonDocument> Sent { get; } = new();
        public void Send(string message) { lock (Sent) Sent.Add(JsonDocument.Parse(message)); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public IReadOnlyList<JsonElement> OfType(string type)
        {
            lock (Sent)
                return Sent.Where(d => d.RootElement.GetProperty("type").GetString() == type)
                    .Select(d => d.RootElement.GetProperty("payload")).ToList();
        }
    }

    private static (CredentialPromptService Service, RecordingTransport Transport) Create(TimeSpan? budget = null)
    {
        var transport = new RecordingTransport();
        var service = new CredentialPromptService(
            new MessageSender(transport, new JsonSerializerOptions()), new CredentialPromptState());
        if (budget is { } b) service.ReplacementPromptTimeout = b;
        return (service, transport);
    }

    private static async Task<string> RequestIdAsync(RecordingTransport transport)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            if (transport.OfType("auth:confirm-required") is { Count: > 0 } asked)
                return asked[0].GetProperty("requestId").GetString()!;
            await Task.Delay(10);
        }
        throw new TimeoutException("no auth:confirm-required was sent");
    }

    // ---- the GUI confirmer says who decided --------------------------------------------------

    [Fact]
    public async Task APromptThatTimesOut_IsUnanswered_NotDeclined()
    {
        var (service, transport) = Create(TimeSpan.FromMilliseconds(100));

        var answer = await service.AskReplaceAsync("Ubuntu-24.04",
            new ServerReplacementContext(Local, Remote), CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ServerReplacementAnswer.Unanswered, answer);
        Assert.Single(transport.OfType("auth:confirm-expired")); // the dialog is taken down
    }

    [Fact]
    public async Task ACancelledConnect_IsUnanswered()
    {
        var (service, transport) = Create();
        using var cts = new CancellationTokenSource();

        var asking = service.AskReplaceAsync("k", new ServerReplacementContext(Local, Remote), cts.Token);
        await RequestIdAsync(transport);
        cts.Cancel();

        Assert.Equal(ServerReplacementAnswer.Unanswered, await asking.WaitAsync(TestTimeouts.Hang));
    }

    [Theory]
    [InlineData("no", ServerReplacementAnswer.Declined)]
    [InlineData("yes", ServerReplacementAnswer.Approved)]
    public async Task AClick_IsTheUsersAnswer(string credential, ServerReplacementAnswer expected)
    {
        var (service, transport) = Create();

        var asking = service.AskReplaceAsync("k", new ServerReplacementContext(Local, Remote), CancellationToken.None);
        service.HandleResponse(await RequestIdAsync(transport), credential);

        Assert.Equal(expected, await asking.WaitAsync(TestTimeouts.Hang));
        Assert.Empty(transport.OfType("auth:confirm-expired"));
    }

    [Fact]
    public async Task ADismissedDialog_IsADecline_TheUserSawIt()
    {
        var (service, transport) = Create();

        var asking = service.AskReplaceAsync("k", new ServerReplacementContext(Local, Remote), CancellationToken.None);
        service.HandleCancel(await RequestIdAsync(transport));

        Assert.Equal(ServerReplacementAnswer.Declined, await asking.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task TheBoolForm_StillReadsEveryNonApprovalAsFalse()
    {
        var (service, _) = Create(TimeSpan.FromMilliseconds(50));
        Assert.False(await service.ConfirmReplaceAsync("k", new ServerReplacementContext(Local, Remote), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task NoConfirmerWired_IsUnanswered()
    {
        // Nobody was asked, so nobody declined.
        Assert.Equal(ServerReplacementAnswer.Unanswered,
            await RefuseServerReplacement.Instance.AskReplaceAsync("k", default, CancellationToken.None));
        Assert.False(await RefuseServerReplacement.Instance.ConfirmReplaceAsync("k", default, CancellationToken.None));
    }

    // ---- the connection records what it kept -------------------------------------------------

    private sealed class FixedAnswer(ServerReplacementAnswer answer) : IServerReplacementConfirmer
    {
        public Task<bool> ConfirmReplaceAsync(string connectionKey, ServerReplacementContext context, CancellationToken ct)
            => Task.FromResult(answer == ServerReplacementAnswer.Approved);

        public Task<ServerReplacementAnswer> AskReplaceAsync(string connectionKey, ServerReplacementContext context, CancellationToken ct)
            => Task.FromResult(answer);
    }

    [Theory]
    [InlineData(ServerReplacementAnswer.Unanswered)]
    [InlineData(ServerReplacementAnswer.Declined)]
    public async Task AKeptServer_IsRecordedOnTheConnection_WithWhy(ServerReplacementAnswer answer)
    {
        using var connection = new WslConnection(new WslTransportConfig { Distro = "Ubuntu-24.04" })
        {
            ReplacementConfirmer = new FixedAnswer(answer)
        };
        var decision = ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true);

        Assert.False(await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None));

        var notice = Assert.IsType<OlderServerNotice>(connection.OlderServer);
        Assert.Equal(answer, notice.Answer);
        Assert.Equal(Local, notice.LocalVersion);
        Assert.Equal(Remote, notice.RemoteVersion);
    }

    [Fact]
    public async Task AnApprovedReplacement_LeavesNoNotice()
    {
        using var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" })
        {
            ReplacementConfirmer = new FixedAnswer(ServerReplacementAnswer.Approved)
        };
        var decision = ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true);

        Assert.True(await connection.ConfirmDeploymentAsync(decision, Local, Remote, CancellationToken.None));
        Assert.Null(connection.OlderServer);
    }

    /// <summary>
    /// A live upgrade the server refused. Over a save, a restart is not offered: it would lose what is not saved, and the upgrade runs by
    /// itself later. For any other reason the older server is offered.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedLiveUpgrade_IsOfferedAsARestart_OnlyWhenNoSaveWasWhy(bool overASave)
    {
        using var manager = new FakeHostManager();
        var offered = 0;
        var settled = new TaskCompletionSource<LiveUpgradePhase?>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OlderServerAttached += (_, _) => { Interlocked.Increment(ref offered); settled.TrySetResult(null); };
        manager.LiveUpgradeStatusChanged += (_, e) => { if (e.Phase == LiveUpgradePhase.WaitingForSave) settled.TrySetResult(e.Phase); };
        manager.Host = c =>
        {
            c.RefusesTheUpgrade(_ => overASave
                ? new { total = 0, liveUpgrade = true, noImpact = true, notSaved = "the disk is full" }
                : new { total = 0, liveUpgrade = true, noImpact = true });
            return Task.CompletedTask;
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));

        Assert.Equal(overASave ? LiveUpgradePhase.WaitingForSave : (LiveUpgradePhase?)null, await settled.Task.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(overASave ? 0 : 1, offered);
    }

    private sealed class UpgradesByItself : IServerReplacementConfirmer
    {
        public bool AutoUpgradesLive => true;
        public Task<bool> ConfirmReplaceAsync(string connectionKey, ServerReplacementContext context, CancellationToken ct) => Task.FromResult(false);
    }

    /// <summary>
    /// The connection is lost and back while an automatic upgrade waits for a chat's turn, before the wait has noticed: the upgrade goes on
    /// over the new one. Its plan would otherwise hold the chats' queues on the server with nobody following it.
    /// </summary>
    [Fact]
    public async Task AnUpgradeThatWaitsForChats_GoesOnOverTheNextConnection()
    {
        using var manager = new FakeHostManager();
        var announced = System.Threading.Channels.Channel.CreateUnbounded<FakeHostConnection>();
        manager.Host = async c =>
        {
            c.Answers(method =>
            {
                if (method == "server.announceShutdown") announced.Writer.TryWrite(c);
                return method switch
                {
                    "server.shutdownPreview" => new { total = 0, liveUpgrade = true, noImpact = false, defer = true, chats = 1,
                        chatClasses = new { defers = 1, resumes = 0, asks = 0 } },
                    _ => (object)new { id = "sd-1", pending = true, plan = new { id = "sd-1", action = "replace", untilIdle = true } },
                };
            });
            c.ReplacementConfirmer = new UpgradesByItself();
            await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var first = await announced.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        first.Drop();

        Assert.NotSame(first, await announced.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>
    /// The upgrade breaks the connect it runs in and leaves the old build on the host. The reconnect that follows finds the same older
    /// server: it is offered, with the reason, and not upgraded again, which would lose the connection again without end.
    /// </summary>
    [Fact]
    public async Task AnUpgradeThatLostTheConnection_IsOfferedAfterwards_NotRepeated()
    {
        using var manager = new FakeHostManager();
        var upgrades = 0;
        var offered = new TaskCompletionSource<OlderServerNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OlderServerAttached += (_, e) => offered.TrySetResult(e.Notice);
        manager.Host = async c =>
        {
            c.Answers(method => method == "server.shutdownPreview"
                ? new { total = 0, liveUpgrade = true, noImpact = true }
                : new { id = "", pending = false });
            // The manager's own approval for this one connect, when it has come to upgrade, stands in front of this confirmer.
            if (c.ReplacementConfirmer is RefuseServerReplacement) c.ReplacementConfirmer = new UpgradesByItself();
            if (!await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                return;
            // A second one would be the fault. It comes up, and nothing is ever offered.
            if (Interlocked.Increment(ref upgrades) == 1) throw new IOException("the swap did not answer");
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));

        var notice = await offered.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(ServerReplacementAnswer.Declined, notice.Answer);
        Assert.NotNull(notice.UpgradeFailure);
        Assert.Equal(1, upgrades);
    }

    /// <summary>
    /// After a failed upgrade the user asks for it "when idle" and then cancels: they kept the older server, so the next connection offers it
    /// again and does not upgrade it.
    /// </summary>
    [Fact]
    public async Task AFailedUpgradeTheUserAskedForAgainAndCancelled_IsNotStartedByTheNextConnection()
    {
        using var manager = new FakeHostManager();
        var upgrades = 0;
        FakeHostConnection? current = null;
        var offers = System.Threading.Channels.Channel.CreateUnbounded<OlderServerNotice>();
        manager.OlderServerAttached += (_, e) => offers.Writer.TryWrite(e.Notice);
        manager.Host = async c =>
        {
            c.Answers(method => method switch
            {
                "server.shutdownPreview" => new { total = 0, liveUpgrade = true, noImpact = true },
                "server.announceShutdown" => new { id = "sd-1", pending = true, plan = new { id = "sd-1", action = "replace", untilIdle = true } },
                _ => (object)new { id = "", pending = false },
            });
            if (c.ReplacementConfirmer is RefuseServerReplacement) c.ReplacementConfirmer = new UpgradesByItself();
            if (await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None)
                && Interlocked.Increment(ref upgrades) == 1)
                throw new IOException("the swap did not answer");
            Volatile.Write(ref current, c);
        };
        Task<OlderServerNotice> Offered() => offers.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        await Offered();
        Assert.True(manager.ReplaceOlderServer("box", ServerReplaceMode.WhenIdle));
        Assert.True(manager.CancelPendingReplace("box"));
        await Offered();
        Volatile.Read(ref current)!.Drop();

        Assert.NotNull((await Offered()).UpgradeFailure);
        Assert.Equal(1, upgrades);
    }

    /// <summary>
    /// The connection is lost and back while an automatic upgrade waits for a chat's turn, and the user cancels before the wait has noticed:
    /// the older server is offered, and the upgrade does not begin again on the new connection.
    /// </summary>
    [Fact]
    public async Task AWaitForChatsCancelledRightAfterAReconnect_DoesNotBeginAgain()
    {
        using var manager = new FakeHostManager();
        var announced = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeHostConnection? first = null;
        manager.OlderServerAttached += (_, _) => offered.TrySetResult();
        manager.BridgeReconnected += (_, _) => back.TrySetResult();
        manager.Host = async c =>
        {
            Interlocked.CompareExchange(ref first, c, null);
            c.Answers(method =>
            {
                if (method == "server.announceShutdown") announced.Writer.TryWrite(true);
                return method switch
                {
                    "server.shutdownPreview" => new { total = 0, liveUpgrade = true, noImpact = false, defer = true, chats = 1,
                        chatClasses = new { defers = 1, resumes = 0, asks = 0 } },
                    "server.shutdownStatus" => new { pending = false },
                    _ => (object)new { id = "sd-1", pending = true, plan = new { id = "sd-1", action = "replace", untilIdle = true } },
                };
            });
            c.ReplacementConfirmer = new UpgradesByItself();
            await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        await announced.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        first!.Drop();
        await back.Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(manager.CancelPendingReplace("box"));

        await offered.Task.WaitAsync(TestTimeouts.Hang);
        // Nothing says that no further upgrade will come: one that did would be announced within moments.
        await Assert.ThrowsAsync<TimeoutException>(() => announced.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(500)));
    }

    /// <summary>
    /// "Keep older server" while the host is reconnecting, on an upgrade that waits there: the server still holds its plan. The next
    /// connection ends that plan and offers the server, and no upgrade comes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerKeptWhileItsHostIsAway_StaysAfterTheReconnect(bool startedByItself)
    {
        using var manager = new FakeHostManager();
        int connects = 0, upgrades = 0, announced = 0;
        var held = false; // the server's plan
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var away = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var comesBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeHostConnection? first = null;
        manager.OlderServerAttached += (_, _) => offered.TrySetResult();
        manager.Host = async c =>
        {
            var again = Interlocked.Increment(ref connects) > 1;
            if (again)
            {
                away.TrySetResult();
                await comesBack.Task.WaitAsync(TestTimeouts.Hang);
            }
            else first = c;
            c.Answers(method =>
            {
                if (method == "server.shutdownPreview")
                    return new { total = 0, liveUpgrade = true, noImpact = false, defer = true, chats = 1, chatClasses = new { defers = 1, resumes = 0, asks = 0 } };
                if (method == "server.announceShutdown")
                {
                    Volatile.Write(ref held, true);
                    Interlocked.Increment(ref announced);
                    waiting.TrySetResult();
                }
                if (method == "server.cancelShutdown")
                {
                    Volatile.Write(ref held, false);
                    ended.TrySetResult();
                }
                if (!Volatile.Read(ref held)) return new { pending = false };
                return new { id = "sd-1", pending = true, plan = new { id = "sd-1", action = "replace", untilIdle = true, liveUpgrade = true,
                    requestedBy = "window", reason = startedByItself ? ShutdownNegotiation.AutomaticReason : "replaced by a newer build" } };
            });
            if (c.ReplacementConfirmer is RefuseServerReplacement)
                c.ReplacementConfirmer = startedByItself || again ? new UpgradesByItself() : new FixedAnswer(ServerReplacementAnswer.ReplaceWhenIdle);
            if (await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                Interlocked.Increment(ref upgrades);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        await waiting.Task.WaitAsync(TestTimeouts.Hang);
        first!.Drop();
        await away.Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(manager.CancelPendingReplace("box"));
        comesBack.SetResult();

        await ended.Task.WaitAsync(TestTimeouts.Hang);
        await offered.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal((1, 0), (announced, upgrades));
    }

    /// <summary>
    /// "Keep older server" while an automatic upgrade asks what would be cut off: before it waits for the chats (the first look), when the
    /// wait begins (the second), and just after the server said that it may go (the third). Nothing is replaced, no plan is announced
    /// after the choice, and the server is offered.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public async Task AServerKeptWhileTheUpgradeLooks_IsNotUpgraded(int keptAtLook, int plans)
    {
        using var manager = new FakeHostManager();
        int looks = 0, upgrades = 0, announced = 0;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.LiveUpgradeStatusChanged += (_, e) => { if (e.Phase is LiveUpgradePhase.Failed or LiveUpgradePhase.Upgraded) settled.TrySetResult(); };
        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OlderServerAttached += (_, _) => offered.TrySetResult();
        manager.Host = async c =>
        {
            c.Answers(method =>
            {
                if (method == "server.announceShutdown") Interlocked.Increment(ref announced);
                if (method != "server.shutdownPreview") return new { id = "sd-1", pending = false, proceeding = true };
                if (Interlocked.Increment(ref looks) == keptAtLook) Assert.True(manager.CancelPendingReplace("box"));
                return new { total = 0, liveUpgrade = true, noImpact = false, defer = true, chats = 1, chatClasses = new { defers = 1, resumes = 0, asks = 0 } };
            });
            if (c.ReplacementConfirmer is RefuseServerReplacement) c.ReplacementConfirmer = new UpgradesByItself();
            if (await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                Interlocked.Increment(ref upgrades);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));

        await settled.Task.WaitAsync(TestTimeouts.Hang);
        await offered.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal((keptAtLook, plans, 0), (looks, announced, upgrades));
    }

    /// <summary>The same for a replace the user asked for: they keep the server just as it says that the replace may go.</summary>
    [Fact]
    public async Task AReplaceTheUserAskedForAndTookBackAtTheGoAhead_DoesNotCome()
    {
        using var manager = new FakeHostManager();
        var replaced = 0;
        var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OlderServerAttached += (_, _) => offered.TrySetResult();
        manager.OlderServerReplacing += (_, _) => over.TrySetResult();
        manager.Host = async c =>
        {
            c.Answers(method =>
            {
                if (method == "server.announceShutdown") Assert.True(manager.CancelPendingReplace("box"));
                return new { id = "sd-1", pending = false, proceeding = true };
            });
            if (c.ReplacementConfirmer is RefuseServerReplacement) c.ReplacementConfirmer = new FixedAnswer(ServerReplacementAnswer.ReplaceAfterWarning);
            if (await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                Interlocked.Increment(ref replaced);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));

        await offered.Task.WaitAsync(TestTimeouts.Hang);
        // Nothing says that no replace will come: one that did would begin within moments.
        await Assert.ThrowsAsync<TimeoutException>(() => over.Task.WaitAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(0, replaced);
    }

    /// <summary>
    /// The host is back before a "when idle" wait has noticed that its connection is gone: the wait goes on over the new one, and the
    /// server is replaced when it says so.
    /// </summary>
    [Fact]
    public async Task AWhenIdleReplace_GoesOnAfterAQuickReconnect()
    {
        using var manager = new FakeHostManager();
        int connects = 0;
        var idle = false;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeHostConnection? first = null;
        manager.BridgeReconnected += (_, _) => back.TrySetResult();
        manager.Host = async c =>
        {
            var again = Interlocked.Increment(ref connects) > 1;
            if (!again) first = c;
            c.Answers(method =>
            {
                if (method == "server.announceShutdown") waiting.TrySetResult();
                return new { id = "sd-1", pending = !Volatile.Read(ref idle), proceeding = Volatile.Read(ref idle),
                    plan = new { id = "sd-1", action = "replace", untilIdle = true, reason = "replaced by a newer build" } };
            });
            if (c.ReplacementConfirmer is RefuseServerReplacement)
                c.ReplacementConfirmer = new FixedAnswer(again ? ServerReplacementAnswer.Declined : ServerReplacementAnswer.ReplaceWhenIdle);
            if (await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                replaced.TrySetResult();
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        await waiting.Task.WaitAsync(TestTimeouts.Hang);
        first!.Drop();
        await back.Task.WaitAsync(TestTimeouts.Hang);
        Volatile.Write(ref idle, true);

        await replaced.Task.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>An upgrade the user asked for that loses the connection: the reconnect offers the older server and starts no upgrade of its own.</summary>
    [Fact]
    public async Task AnUpgradeTheUserAskedForThatLostTheConnection_IsOfferedAfterwards_NotRepeated()
    {
        using var manager = new FakeHostManager();
        int connects = 0, upgrades = 0;
        var offered = new TaskCompletionSource<OlderServerNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OlderServerAttached += (_, e) => offered.TrySetResult(e.Notice);
        manager.Host = async c =>
        {
            c.Answers(method => method == "server.shutdownPreview"
                ? new { total = 0, liveUpgrade = true, noImpact = true }
                : new { id = "", pending = false });
            // The first connect is where the user chooses the replace. The manager's approval for it stands in front of these.
            if (c.ReplacementConfirmer is RefuseServerReplacement)
                c.ReplacementConfirmer = Interlocked.Increment(ref connects) == 1
                    ? new FixedAnswer(ServerReplacementAnswer.ReplaceAfterWarning) : new UpgradesByItself();
            if (!await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                return;
            if (Interlocked.Increment(ref upgrades) == 1) throw new IOException("the swap did not answer");
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));

        Assert.NotNull((await offered.Task.WaitAsync(TestTimeouts.Hang)).UpgradeFailure);
        Assert.Equal(1, upgrades);
    }

    /// <summary>
    /// The replace comes up, on the older server and without a failure: the server is offered at once, and not upgraded again. The same
    /// when that connection is lost before anyone looked at it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplaceThatCameBackOnTheOlderServer_IsOffered_NotRepeated(bool lostAtOnce)
    {
        using var manager = new FakeHostManager();
        int upgrades = 0, lost = 0;
        var offered = new TaskCompletionSource<OlderServerNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OlderServerAttached += (_, e) => offered.TrySetResult(e.Notice);
        manager.BridgeReconnected += (_, e) =>
        {
            if (lostAtOnce && Interlocked.Increment(ref lost) == 1) ((FakeHostConnection)e.NewBridge).Drop();
        };
        manager.Host = async c =>
        {
            c.Answers(method => method == "server.shutdownPreview"
                ? new { total = 0, liveUpgrade = true, noImpact = true }
                : new { id = "", pending = false });
            // An approval the manager gave is not used: the connect leaves the server as it is.
            if (c.ReplacementConfirmer is not RefuseServerReplacement) Interlocked.Increment(ref upgrades);
            c.ReplacementConfirmer = new UpgradesByItself();
            await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));

        Assert.NotNull((await offered.Task.WaitAsync(TestTimeouts.Hang)).UpgradeFailure);
        Assert.Equal(1, upgrades);
    }

    /// <summary>
    /// The server refuses the upgrade over a save, saves, and then waits for a chat's turn when the connection is lost: that the upgrade
    /// was tried before does not end it, and it goes on over the next connection.
    /// </summary>
    [Fact]
    public async Task ARefusedUpgradeThatThenWaitsForChats_GoesOnOverTheNextConnection()
    {
        using var manager = new FakeHostManager();
        var announced = System.Threading.Channels.Channel.CreateUnbounded<FakeHostConnection>();
        var refused = 0; // looks at the server since it refused
        manager.Host = async c =>
        {
            object Answer(string method)
            {
                if (method == "server.announceShutdown") announced.Writer.TryWrite(c);
                if (method != "server.shutdownPreview")
                    return new { id = "sd-1", pending = true, plan = new { id = "sd-1", action = "replace", untilIdle = true } };
                return (Volatile.Read(ref refused) == 0 ? 0 : Interlocked.Increment(ref refused)) switch
                {
                    0 => new { total = 0, liveUpgrade = true, noImpact = true },
                    2 => new { total = 0, liveUpgrade = true, noImpact = true, notSaved = "the disk is full" },
                    _ => new { total = 0, liveUpgrade = true, noImpact = false, defer = true, chats = 1,
                        chatClasses = new { defers = 1, resumes = 0, asks = 0 } },
                };
            }
            c.Answers(Answer);
            if (c.ReplacementConfirmer is RefuseServerReplacement) c.ReplacementConfirmer = new UpgradesByItself();
            if (!await c.ConfirmDeploymentAsync(ServerDeployment.Evaluate("/embedded", Local, Remote, socketRunning: true), Local, Remote, CancellationToken.None))
                return;
            Volatile.Write(ref refused, 1);
            c.RefusesTheUpgrade(Answer);
        };

        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var first = await announced.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        first.Drop();

        FakeHostConnection next;
        do next = await announced.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);
        while (ReferenceEquals(first, next));
    }

    [Fact]
    public void ReplaceOlderServer_ForAKeyNobodyOwns_DoesNothing()
    {
        using var manager = new WslConnectionManager();
        Assert.False(manager.ReplaceOlderServer("no-such-distro"));
        Assert.False(manager.ReplaceOlderServer(""));
    }
}
