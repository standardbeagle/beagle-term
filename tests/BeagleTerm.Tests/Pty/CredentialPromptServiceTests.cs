using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The GUI's answers to the two human questions the connect path can ask, and the budget it gives
/// a person to answer them.
/// </summary>
public class CredentialPromptServiceTests
{
    private sealed class RecordingTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public List<JsonDocument> Sent { get; } = new();

        public void Send(string message)
        {
            lock (Sent) Sent.Add(JsonDocument.Parse(message));
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public IReadOnlyList<JsonElement> PayloadsOfType(string type)
        {
            lock (Sent)
            {
                return Sent
                    .Where(d => d.RootElement.GetProperty("type").GetString() == type)
                    .Select(d => d.RootElement.GetProperty("payload"))
                    .ToList();
            }
        }
    }

    // A per-test state, never CredentialPromptState.Shared: the shared one is process-wide by
    // design (a webview reload must not lose an in-flight question), which is exactly what would
    // leak remembered answers from one test into the next.
    private static (CredentialPromptService service, RecordingTransport transport) Create(
        CredentialPromptState? state = null)
    {
        var transport = new RecordingTransport();
        return (new CredentialPromptService(
                    new MessageSender(transport, new JsonSerializerOptions()),
                    state ?? new CredentialPromptState()),
                transport);
    }

    private static async Task<string> WaitForRequestIdAsync(RecordingTransport transport, int index)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            var payloads = transport.PayloadsOfType("auth:confirm-required");
            if (payloads.Count > index)
                return payloads[index].GetProperty("requestId").GetString()!;
            await Task.Delay(10);
        }

        throw new TimeoutException($"no auth:confirm-required #{index} was sent");
    }

    private static async Task<JsonElement> WaitForConfirmAsync(RecordingTransport transport, int index)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            var payloads = transport.PayloadsOfType("auth:confirm-required");
            if (payloads.Count > index) return payloads[index];
            await Task.Delay(10);
        }

        throw new TimeoutException($"no auth:confirm-required #{index} was sent");
    }

    // ---- A: an approval is about a BUILD, not about a host ----

    [Fact]
    public async Task ApprovingOneRemoteBuild_DoesNotApproveReplacingADifferentOne()
    {
        // Two GUI processes sharing a host each cached a "yes" for that host and then replaced
        // each other's daemon for the whole TTL with nobody being asked again — every replacement
        // changed what was running there, and every one was covered by an answer given about a
        // build that no longer existed. The remote version is part of the key so the answer stops
        // applying the moment the host stops running the thing it was given for.
        var (service, transport) = Create();

        var first = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs-A"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "yes");
        Assert.True(await first);

        var second = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs-B"), CancellationToken.None);
        var secondRequestId = await WaitForRequestIdAsync(transport, 1);
        service.HandleResponse(secondRequestId, "no");

        Assert.False(await second);
    }

    [Fact]
    public async Task AnApprovalIsSpent_OnceTheHostHasMovedToAnotherBuild()
    {
        // The single-use half. Approving build A, then being asked about build B, means the
        // approval for A described a state of the world that is gone: if A somehow comes back it
        // is a new decision, not a remembered one. Without this the ping-pong survives a round
        // trip — each side's stale "yes" waits in the cache for the other's daemon to reappear.
        var (service, transport) = Create();

        var first = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "build-A"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "yes");
        Assert.True(await first);

        var second = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "build-B"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 1), "no");
        Assert.False(await second);

        // Back to build A: it must be ASKED, not answered from the spent approval.
        var third = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "build-A"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 2), "no");
        Assert.False(await third);
        Assert.Equal(3, transport.PayloadsOfType("auth:confirm-required").Count);
    }

    [Fact]
    public async Task AnApprovalIsSpent_WhenTheReplacementHappens_SoTheOtherBuildComingBackIsAsked()
    {
        // The storm the version key could not stop: two windows on builds A and B, one host. From
        // A's side the host only ever runs B (A is a no-op), so A's "yes, replace B" never saw a
        // version change and kept approving every takeover for ten minutes — B's the same in
        // reverse. Measured: one host's server flipped A/B every ~12s. The approval must die with the
        // replacement it bought.
        var (service, transport) = Create();

        var first = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("A", "B"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "yes");
        Assert.True(await first);

        service.ReplacementPerformed("u@host:22", ServerReplacementQuestion.VersionMismatch);

        // B is back (the other window took the host again): asked, not answered from the cache.
        var second = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("A", "B"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 1), "no");
        Assert.False(await second);
        Assert.Equal(2, transport.PayloadsOfType("auth:confirm-required").Count);
    }

    [Fact]
    public async Task WithoutAReplacement_ARetriedConnectIsStillAnsweredFromTheCache()
    {
        // The other half: a reconnect storm that never got as far as replacing anything (an upload
        // that keeps failing) is still asked once, which is what the cache is for.
        var (service, transport) = Create();

        var first = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("A", "B"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "yes");
        Assert.True(await first);

        Assert.True(await service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("A", "B"), CancellationToken.None));
        Assert.Single(transport.PayloadsOfType("auth:confirm-required"));
    }

    [Fact]
    public async Task AnUnknownRemoteVersion_IsItsOwnAnswerKey()
    {
        // "I could not read the version" is not "the version is blank", and neither is a stand-in
        // for a real hash. An answer given when we could not tell what was running must not cover
        // a later ask where we can.
        var (service, transport) = Create();

        var unknown = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", null), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "no");
        Assert.False(await unknown);

        var known = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 1), "yes");
        Assert.True(await known);
    }

    // ---- B: the dialog must count down from the backend's budget ----

    [Fact]
    public async Task TheConfirmRequest_CarriesTheBudgetTheBackendWillActuallyWait()
    {
        // The dialog shipped counting down from the credential prompt's 180s while this gave up
        // at 60s and dropped the requestId, so a click at t=90s answered into nothing: a silent
        // no-op the user read as an approval. The dialog can only count down from the real number
        // if the real number is on the wire.
        var (service, transport) = Create();
        service.ReplacementPromptTimeout = TimeSpan.FromSeconds(37);

        var pending = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        var payload = await WaitForConfirmAsync(transport, 0);

        Assert.Equal(37_000, payload.GetProperty("timeoutMs").GetInt32());

        service.HandleResponse(payload.GetProperty("requestId").GetString()!, "no");
        await pending;
    }

    [Fact]
    public async Task ATimedOutConfirmation_TellsTheFrontendToTakeTheDialogDown()
    {
        // Otherwise the dialog outlives the request it belongs to and every button on it answers
        // a requestId nothing is listening for.
        var (service, transport) = Create();
        service.ReplacementPromptTimeout = TimeSpan.FromMilliseconds(150);

        Assert.False(await service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None));

        var expired = transport.PayloadsOfType("auth:confirm-expired");
        Assert.Single(expired);
        Assert.Equal("u@host:22", expired[0].GetProperty("connectionKey").GetString());
        Assert.Equal(await WaitForRequestIdAsync(transport, 0),
            expired[0].GetProperty("requestId").GetString());
    }

    // ---- C: the state outlives the router that built the service ----

    [Fact]
    public async Task AnAnswerThroughANewService_ResolvesARequestTheOldOneIssued()
    {
        // A webview reload builds a new MessageRouter and a new CredentialPromptService, then
        // overwrites the confirmer on the static connection managers with it. With the pending map
        // on the instance, the reply to a dialog that was already on screen reached a service that
        // had never heard of that requestId: it was dropped, the connect sat out its whole budget
        // and refused, and the user's click had visibly done nothing.
        var state = new CredentialPromptState();
        var (oldService, oldTransport) = Create(state);
        var pending = oldService.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        var requestId = await WaitForRequestIdAsync(oldTransport, 0);

        var (newService, _) = Create(state);
        newService.HandleResponse(requestId, "yes");

        Assert.True(await pending);
    }

    [Fact]
    public async Task ARememberedAnswer_SurvivesTheServiceBeingRebuilt()
    {
        // The cache exists so one dropped VPN is one question rather than thirty. Losing it on
        // reload put the reconnect storm right back, because the reload IS what a lost connection
        // often produces.
        var state = new CredentialPromptState();
        var (oldService, oldTransport) = Create(state);
        var pending = oldService.ConfirmReplaceAsync("wsl:Ubuntu",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        oldService.HandleResponse(await WaitForRequestIdAsync(oldTransport, 0), "yes");
        Assert.True(await pending);

        var (newService, newTransport) = Create(state);
        Assert.True(await newService.ConfirmReplaceAsync("wsl:Ubuntu",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None));
        Assert.Empty(newTransport.PayloadsOfType("auth:confirm-required"));
    }

    [Fact]
    public async Task ANewRouter_ReAsksAQuestionThatIsStillOpen()
    {
        // Surviving state is not enough: the fresh page has no dialog for a message it never
        // received, so without a re-announce a reload during the question guaranteed the full
        // timeout and a refusal the user never made.
        var state = new CredentialPromptState();
        var (oldService, oldTransport) = Create(state);
        var pending = oldService.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        var requestId = await WaitForRequestIdAsync(oldTransport, 0);

        var (newService, newTransport) = Create(state);
        newService.ResendPending();

        var reasked = Assert.Single(newTransport.PayloadsOfType("auth:confirm-required"));
        Assert.Equal(requestId, reasked.GetProperty("requestId").GetString());
        // The countdown is what is LEFT, never the full budget — a reload must not silently grant
        // the user more time than the connect is willing to wait.
        Assert.InRange(reasked.GetProperty("timeoutMs").GetInt32(), 1, 60_000);

        newService.HandleResponse(requestId, "no");
        Assert.False(await pending);
    }

    [Fact]
    public async Task AnAnsweredQuestion_IsNotReAskedByANewRouter()
    {
        var state = new CredentialPromptState();
        var (service, transport) = Create(state);
        var pending = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "no");
        Assert.False(await pending);

        var (newService, newTransport) = Create(state);
        newService.ResendPending();

        Assert.Empty(newTransport.PayloadsOfType("auth:confirm-required"));
    }

    [Fact]
    public async Task APageThatAsks_IsShownACredentialPromptThatIsStillOpen()
    {
        // The password question was not kept at all, so a reload during it left the connect
        // waiting three minutes on a dialog no page was showing.
        var state = new CredentialPromptState();
        var (service, transport) = Create(state);
        var pending = service.PromptAsync("Password for u@host:");
        var first = Assert.Single(transport.PayloadsOfType("auth:required"));
        var requestId = first.GetProperty("requestId").GetString()!;

        service.ResendPending();

        var asked = transport.PayloadsOfType("auth:required");
        Assert.Equal(2, asked.Count);
        Assert.Equal(requestId, asked[1].GetProperty("requestId").GetString());
        Assert.Equal("Password for u@host:", asked[1].GetProperty("prompt").GetString());

        service.HandleResponse(requestId, "hunter2");
        Assert.Equal("hunter2", await pending.WaitAsync(TestTimeouts.Hang));

        // Answered: nothing left to put back.
        service.ResendPending();
        Assert.Equal(2, transport.PayloadsOfType("auth:required").Count);
    }

    // ---- B7: a question names the host that asks it ----

    [Fact]
    public async Task ACredentialQuestion_NamesItsHost_AndSoDoesItsResend()
    {
        // It carried only its sentence, so with two hosts asking at once the page could not say
        // which one wanted a password, and a second question replaced the first on screen.
        var (service, transport) = Create();
        var provider = service.CreateCancellablePasswordProvider(new CredentialHost("u@devbox:2232", "devbox"));
        var pending = provider("Password for u@devbox:", CancellationToken.None);

        var asked = Assert.Single(transport.PayloadsOfType("auth:required"));
        Assert.Equal("u@devbox:2232", asked.GetProperty("connectionKey").GetString());
        Assert.Equal("devbox", asked.GetProperty("hostLabel").GetString());
        Assert.Equal("Password for u@devbox:", asked.GetProperty("prompt").GetString());

        service.ResendPending();
        var reasked = transport.PayloadsOfType("auth:required")[1];
        Assert.Equal(asked.GetProperty("requestId").GetString(), reasked.GetProperty("requestId").GetString());
        Assert.Equal("u@devbox:2232", reasked.GetProperty("connectionKey").GetString());
        Assert.Equal("devbox", reasked.GetProperty("hostLabel").GetString());

        service.HandleResponse(asked.GetProperty("requestId").GetString()!, "hunter2");
        Assert.Equal("hunter2", await pending.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ACredentialQuestionWithNoHost_SaysSoRatherThanGuessing()
    {
        // A raw ssh:// PTY has no session server and so no connection key: the field is null,
        // never a made-up key the page would match against some other host's row.
        var (service, transport) = Create();
        var provider = service.CreateCancellablePasswordProvider(
            CredentialHost.Of(new SshTransportConfig { Hostname = "devbox", Username = "u" }));
        var pending = provider("Password for u@devbox:", CancellationToken.None);

        var asked = Assert.Single(transport.PayloadsOfType("auth:required"));
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("connectionKey").ValueKind);
        Assert.Equal("devbox", asked.GetProperty("hostLabel").GetString());

        service.HandleCancel(asked.GetProperty("requestId").GetString()!);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ACredentialQuestionNobodyAnswered_TellsThePageToTakeItsDialogDown()
    {
        // The connect gave up (its budget fired) and nothing told the page, so the dialog stayed up
        // taking a password for a request nothing was listening for.
        var (service, transport) = Create();
        using var budget = new CancellationTokenSource();
        var pending = service.CreateCancellablePasswordProvider(new CredentialHost("u@a:22", "a"))(
            "Password for u@a:", budget.Token);
        var requestId = Assert.Single(transport.PayloadsOfType("auth:required"))
            .GetProperty("requestId").GetString()!;

        budget.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeouts.Hang));

        var expired = Assert.Single(transport.PayloadsOfType("auth:expired"));
        Assert.Equal(requestId, expired.GetProperty("requestId").GetString());
        // Only the id: the notice never carries the question's text or any answer.
        Assert.Single(expired.EnumerateObject());
    }

    [Fact]
    public async Task AnAnsweredOrDismissedCredentialQuestion_IsNotReportedExpired()
    {
        var (service, transport) = Create();
        var answered = service.PromptAsync("Password for u@a:");
        service.HandleResponse(transport.PayloadsOfType("auth:required")[0].GetProperty("requestId").GetString()!, "x");
        await answered.WaitAsync(TestTimeouts.Hang);

        var dismissed = service.PromptAsync("Password for u@b:");
        service.HandleCancel(transport.PayloadsOfType("auth:required")[1].GetProperty("requestId").GetString()!);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dismissed.WaitAsync(TestTimeouts.Hang));

        Assert.Empty(transport.PayloadsOfType("auth:expired"));
    }

    [Fact]
    public void AHostsCredentialIdentity_IsItsConfigsConnectionKeyAndLabel()
    {
        var config = new WorkspaceTransportConfig { Hostname = "devbox", Port = 2232, Username = "u" };
        var host = CredentialHost.Of(config);
        Assert.Equal(config.ConnectionKey, host.ConnectionKey);
        Assert.Equal("u@devbox:2232", host.ConnectionKey);
        Assert.Equal("devbox", host.HostLabel);
    }

    [Fact]
    public async Task TheReplaceQuestion_NamesItsHost()
    {
        var (service, transport) = Create();
        var pending = service.ConfirmReplaceAsync("u@devbox:2232",
            new ServerReplacementContext("mine", "theirs", HostLabel: "devbox"), CancellationToken.None);
        var payload = await WaitForConfirmAsync(transport, 0);

        Assert.Equal("u@devbox:2232", payload.GetProperty("connectionKey").GetString());
        Assert.Equal("devbox", payload.GetProperty("hostLabel").GetString());

        service.HandleResponse(payload.GetProperty("requestId").GetString()!, "no");
        await pending;
    }

    // ---- D: a non-answer is not a decision ----

    [Fact]
    public async Task ATimedOutConfirmation_IsNotRememberedAsARefusal()
    {
        // The prompt timing out means nobody decided — the frontend may never have rendered it,
        // or the user was away from the keyboard. Caching that as a "no" took the question off the
        // table for ten minutes with no way to get it back short of waiting the TTL out.
        var (service, transport) = Create();
        service.ReplacementPromptTimeout = TimeSpan.FromMilliseconds(150);

        Assert.False(await service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None));

        service.ReplacementPromptTimeout = TimeSpan.FromSeconds(60);
        var second = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 1), "yes");

        Assert.True(await second);
    }

    [Fact]
    public async Task ADismissedConfirmation_IsNotRememberedAsARefusal()
    {
        // Same rule for a cancel: it refuses THIS connect (the safe outcome — an older daemon
        // rather than dead sessions) but it is not a decision about the next one.
        var (service, transport) = Create();

        var first = service.ConfirmReplaceAsync("wsl:Ubuntu",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        service.HandleCancel(await WaitForRequestIdAsync(transport, 0));
        Assert.False(await first);

        var second = service.ConfirmReplaceAsync("wsl:Ubuntu",
            new ServerReplacementContext("mine", "theirs"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 1), "yes");

        Assert.True(await second);
    }

    [Fact]
    public async Task ApprovingTheDeployQuestion_DoesNotAlsoApproveKillingAnUnrecognisedDaemon()
    {
        // Two semantically different confirmations share this service. Keyed on the connection
        // alone, "yes, deploy the newer build" silently pre-approved "yes, kill the daemon whose
        // health reply you cannot parse" for the whole cache TTL — the destructive act the second
        // gate exists to guard.
        var (service, transport) = Create();

        var deploy = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("aaa", "bbb"), CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 0), "yes");
        Assert.True(await deploy);

        // The unrecognised-health question must be ASKED, not answered from the deploy's cache.
        var health = service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext(null, null, ServerReplacementQuestion.UnrecognizedHealth),
            CancellationToken.None);
        var healthRequestId = await WaitForRequestIdAsync(transport, 1);
        service.HandleResponse(healthRequestId, "no");

        Assert.False(await health);

        // ...and the deploy answer is still remembered, so a reconnect storm asks once.
        var again = await service.ConfirmReplaceAsync("u@host:22",
            new ServerReplacementContext("aaa", "bbb"), CancellationToken.None);
        Assert.True(again);
        Assert.Equal(2, transport.PayloadsOfType("auth:confirm-required").Count);
    }

    [Fact]
    public async Task DecliningTheDeployQuestion_StillLetsTheHealthQuestionBeAsked()
    {
        // The symmetric half: a "no" to the upgrade used to answer the health question too, so a
        // wedged daemon was never offered for restart and the connect degraded with no prompt.
        var (service, transport) = Create();

        var deploy = service.ConfirmReplaceAsync("wsl:Ubuntu",
            new ServerReplacementContext("aaa", "bbb"), CancellationToken.None);
        service.HandleCancel(await WaitForRequestIdAsync(transport, 0));
        Assert.False(await deploy);

        var health = service.ConfirmReplaceAsync("wsl:Ubuntu",
            new ServerReplacementContext(null, null, ServerReplacementQuestion.UnrecognizedHealth),
            CancellationToken.None);
        service.HandleResponse(await WaitForRequestIdAsync(transport, 1), "yes");

        Assert.True(await health);
    }

    [Fact]
    public void CredentialPromptBackstop_IsTheAdvertisedHumanBudget()
    {
        // It was hardcoded to 60s while CredentialPrompter.DefaultPromptTimeoutMs documented three
        // minutes and WorkspaceConnection.SshAuthStageCeilingMs was sized from that figure — so
        // the advertised budget was unreachable and a password typed at second 61 went nowhere.
        var (service, _) = Create();

        Assert.Equal(TimeSpan.FromMilliseconds(CredentialPrompter.DefaultPromptTimeoutMs),
            service.PromptBackstop);
    }

    [Fact]
    public async Task CredentialPrompt_IsStillBounded_WhenTheCallerHandsNoToken()
    {
        // The legacy provider shape calls PromptAsync with ct = default; an unbounded pending
        // entry would be a leak, so the backstop still applies — it is just no longer 60s.
        var (service, _) = Create();
        service.PromptBackstop = TimeSpan.FromMilliseconds(150);

        // The outcome is the bound: an unbounded prompt would reach the hang bound, whose
        // TimeoutException is not the cancellation the backstop produces. How soon it gave up is
        // a budget — reported when over, never failed on.
        var started = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.PromptAsync("Password:").WaitAsync(TestTimeouts.Hang));

        PerfBudget.Check("credential prompt backstop (150ms) giving up", started.Elapsed, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CredentialPrompt_AnsweredAfterSixtySeconds_WouldStillResolve()
    {
        // Time-scaled stand-in for the real complaint: the answer arrives LATER than the old
        // hardcoded cap, and must still reach the caller. With the 60s CancelAfter in place, the
        // equivalent (an answer past the cap) was discarded.
        // The backstop is generous (the hang bound): only the answer's lateness relative to the
        // request is under test, and a 5s backstop on the real clock fired on a loaded runner first.
        var (service, transport) = Create();
        service.PromptBackstop = TestTimeouts.Hang;

        var prompt = service.PromptAsync("Password:");

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        string? requestId = null;
        while (requestId is null && DateTime.UtcNow < deadline)
        {
            var payloads = transport.PayloadsOfType("auth:required");
            if (payloads.Count > 0) requestId = payloads[0].GetProperty("requestId").GetString();
            else await Task.Delay(10);
        }

        Assert.NotNull(requestId);
        await Task.Delay(300);
        service.HandleResponse(requestId!, "hunter2");

        Assert.Equal("hunter2", await prompt.WaitAsync(TestTimeouts.Hang));
    }
}
