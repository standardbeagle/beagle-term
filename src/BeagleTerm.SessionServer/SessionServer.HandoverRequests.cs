using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a request finds on a daemon that is handing over (docs/design/live-upgrade.md §5.6): <see cref="DispatchAsync"/> puts
/// every request through <see cref="HandoverGate"/> under the rule <see cref="HandoverPolicy"/> gives it.
/// </summary>
public sealed partial class SessionServer
{
    private readonly HandoverGate _handoverGate = new();

    /// <summary>How long the requests under way get to finish before the upgrade is called off. The terminals still run meanwhile.</summary>
    internal static readonly TimeSpan RequestDrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often one upgrade is tried when a request under way calls it off, and how long it waits in all for such requests to end. Kept
    /// well under what a deploy gives its swap. After that the refusal goes to whoever asked for the upgrade, and the window asks the user.
    /// </summary>
    internal const int MaxRequestTries = 3;

    /// <summary>How long an upgrade waits before the next try when the system gave no handle for a program that runs (<see cref="HandlesStage"/>). A window gives a host 30 s for the whole swap.</summary>
    internal TimeSpan HandlesRetryWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Test seam: opens the handle of a program in place of <see cref="UnixHandles.PidfdOpen"/>; the descriptor, or -1 and the errno.</summary>
    internal Func<int, (int Fd, int Error)>? OpenPidfdForTests { get; set; }

    /// <inheritdoc cref="MaxRequestTries"/>
    internal TimeSpan RequestRetryWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the successor gets to answer a request passed on to it, and this daemon waits for those answers before it stops.</summary>
    internal static readonly TimeSpan PassOnTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the requests for a terminal that are under way get to finish once the successor has the terminals. The terminals run
    /// there meanwhile; only what is asked of them here waits.
    /// </summary>
    internal static readonly TimeSpan LetGoTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Test seam: a longer <see cref="LetGoTimeout"/>, for a test that holds such a request.</summary>
    internal TimeSpan? LetGoTimeoutForTests { get; set; }

    internal const string UpgradingReason = "upgrading";
    private const string RequestsStage = "requests";
    /// <summary>The system gave no handle for a program that runs. Tried again: what holds the descriptors may let go of them.</summary>
    private const string HandlesStage = "handles";
    /// <summary>Not tried again: what a file refuses now it refuses in half a minute too.</summary>
    private const string SaveStage = "save";
    private const string BacklogNotSaved = "the backlog could not be saved";
    internal const string UpgradingMessage = "This host's session server is handing over to a newer one and did not do this; ask again in a few seconds";

    /// <summary>Test seam: the gate requests wait at during a hand-over.</summary>
    internal HandoverGate HandoverGateForTests => _handoverGate;

    internal T HandlerForTests<T>() where T : RpcHandlerBase => Handlers().OfType<T>().Single();

    private IHandoverParticipant[] HandoverParticipants() => [.. Handlers().OfType<IHandoverParticipant>(), _unsavedChoices];

    internal IEnumerable<string> ClientIdsForTests => _clients.Keys;

    /// <summary>Test seam: a shorter <see cref="RequestDrainTimeout"/>, for a test whose request overruns it.</summary>
    internal TimeSpan? RequestDrainTimeoutForTests { get; set; }

    /// <summary>Test seam: runs while requests wait, before anything is described.</summary>
    internal Func<Task>? WhileRequestsWaitForTests { get; set; }

    /// <summary>
    /// Runs the hand-over, and again when a request that did not finish in time called it off and has finished since, or when a
    /// program's handle could not be opened. Here and not at
    /// whoever asked (the window, a deploy, an installer, a command line), so that all of them have it. Between two tries the gate is
    /// open and everything is served.
    /// </summary>
    private async Task<UpgradeOutcome> HandOverAsync(Func<string, int> startAdopter, CancellationToken ct)
    {
        var left = RequestRetryWait;
        for (var attempt = 1; ; attempt++)
        {
            var outcome = await UpgradeCoreAsync(startAdopter, ct).ConfigureAwait(false);
            if (!outcome.Upgraded && outcome.Stage == SaveStage) RefusedOverSave(outcome.Reason);
            else _saveRefusal = null; // not over a save: the next such refusal is a first one again
            if (outcome.Upgraded || outcome.Stage is not (RequestsStage or HandlesStage) || attempt == MaxRequestTries) return outcome;
            if (outcome.Stage == HandlesStage)
            {
                await Task.Delay(HandlesRetryWait, ct).ConfigureAwait(false);
                ServerLog.Log($"live-upgrade: trying again ({attempt + 1} of {MaxRequestTries})");
                continue;
            }
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            if ((await Task.WhenAll(_handoverGate.OverdueDoneAsync(left), BacklogSettledAsync(left)).WaitAsync(ct).ConfigureAwait(false)).Contains(false))
            {
                ServerLog.Log($"live-upgrade: called off, what was under way did not end within {RequestRetryWait.TotalSeconds:0}s more");
                return outcome;
            }
            left = waiting.Elapsed < left ? left - waiting.Elapsed : TimeSpan.Zero;
            ServerLog.Log($"live-upgrade: what was under way has ended; trying again ({attempt + 1} of {MaxRequestTries})");
        }
    }

    // ---- what could not be saved ----

    /// <summary>The last upgrade refused because a file could not be saved: its words, and until when no other is worth trying.</summary>
    private sealed record SaveRefusal(string Why, long Until, int Count);
    private volatile SaveRefusal? _saveRefusal;

    /// <summary>Test seam: the clock <see cref="SaveRefusal.Until"/> is read against.</summary>
    internal Func<long> TicksForTests { get; set; } = static () => Environment.TickCount64;

    /// <summary>A minute, then twice as long each time, up to half an hour: not every file can say when it works again.</summary>
    private void RefusedOverSave(string? why)
    {
        var count = (_saveRefusal?.Count ?? 0) + 1;
        _saveRefusal = new(why ?? "a file could not be saved", TicksForTests() + (long)TimeSpan.FromMinutes(Math.Min(30, 1 << Math.Min(count - 1, 5))).TotalMilliseconds, count);
    }

    /// <summary>
    /// Why an upgrade would be refused over a save now, for the user, or null. Whoever wants one waits for this to go and then tries
    /// again (<c>AutoLiveUpgrade</c>), so that a disk that is full for hours delays an upgrade and does not end it.
    /// </summary>
    internal string? NotSavedForUpgrade()
    {
        foreach (var participant in HandoverParticipants())
            if (participant.NotSaved(TimeSpan.Zero) is { } why) return why;
        if (_processHandler.Ledger?.NotSaved() is { } unrecorded) return unrecorded;
        return _saveRefusal is { } refused && TicksForTests() < refused.Until ? refused.Why : null;
    }

    // ---- the backlog, which acts without being asked ----

    /// <summary>
    /// Before a client is accepted, in a daemon that is taking another's terminals: its backlog waits until it has them. Until then
    /// the other one may still have to go on, and an item running there looks ended here.
    /// </summary>
    private void HoldBacklogUntilAdopted()
    {
        if (!AdoptsFromDonor || _hasHandedTerminals) return;
        _backlogHandler.Service.Hold();
        _backlogHandler.Sources?.Hold();
    }

    private void StartBacklogLoops()
    {
        _backlogHandler.Service.StartLoop();
        _backlogHandler.Sources?.StartLoop();
    }

    /// <summary>
    /// Stops the backlog's own work for a hand-over and saves all of it, or says at which stage it did not: what was under way
    /// did not end in time, or the file does not take it. The backlog goes on then.
    /// </summary>
    private async Task<string?> FreezeBacklogAsync(TimeSpan bound)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        // Nothing to wait for: it could not read what it would hand over, and tries again by itself.
        if (_backlogHandler.Service.IsUnread) return SaveStage;
        // The service first: a start under way may still claim in, or give back to, its source.
        if (!await _backlogHandler.Service.FreezeAsync(bound).ConfigureAwait(false)) return RequestsStage;
        var left = bound > waited.Elapsed ? bound - waited.Elapsed : TimeSpan.Zero;
        var stopped = _backlogHandler.Sources is not { } sources || await sources.FreezeAsync(left).ConfigureAwait(false);
        // Last: a lease given back just now is news to the file too.
        if (stopped && _backlogHandler.Service.Store.SaveAll())
        {
            if (_proofHandler.Drafts is { } drafts) await drafts.HoldAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return null;
        }
        ResumeBacklog();
        return stopped ? SaveStage : RequestsStage;
    }

    /// <summary>This daemon has the terminals: its backlog goes on from what the file says. Does nothing when it was not stopped.</summary>
    private void ResumeBacklog()
    {
        _backlogHandler.Service.ResumeAfterHandover(() => _backlogHandler.Sources?.Thaw());
        _proofHandler.Drafts?.GoOn();
        // An answer that came before that could not go on to its item yet.
        _ = _follow.Schedule();
    }

    private async Task<bool> BacklogSettledAsync(TimeSpan bound) =>
        !(await Task.WhenAll(_backlogHandler.Service.SettledAsync(bound),
            _backlogHandler.Sources?.SettledAsync(bound) ?? Task.FromResult(true)).ConfigureAwait(false)).Contains(false);

    private HandoverRule HandoverRuleOf(JsonRpcRequest request) =>
        HandoverPolicy.RuleFor(request, WorkOf(request.Method), HandlerFor(request.Method)?.HandoverRuleOf(request));

    /// <summary>The successor serves now: what becomes of a request this daemon took and did not act on.</summary>
    private async Task PassOnAsync(ServerClient client, JsonRpcRequest request, HandoverRule rule, CancellationToken ct)
    {
        switch (rule)
        {
            case HandoverRule.HangUp or HandoverRule.HereThenHangUp:
            // The successor makes one that names a handed session wait until this daemon has gone, which would wait for its answer.
            case HandoverRule.HereThenPassOn when request.GetStringParam("sessionManagerId") is not null:
                // No answer is the answer: the connection ends with this daemon, in a moment, and the client asks the next one.
                return;
            case HandoverRule.AskAgain:
            case HandoverRule.HereThenPassOn when HandoverPolicy.ForcesUser(request):
                await RefuseUpgradingAsync(client, request, ct).ConfigureAwait(false);
                return;
            case HandoverRule.StartThere:
                await client.ReplyErrorAsync(request, DrainPolicy.DrainingCode, UpgradingMessage, new
                {
                    reason = DrainPolicy.DrainingReason,
                    code = DrainPolicy.DrainingReason,
                    planId = "upgrade-" + Short(InstanceId),
                    action = "replace",
                    working = 0,
                    needsInput = 0,
                    upgrading = true,
                    daemonInstanceId = InstanceId,
                }, ct).ConfigureAwait(false);
                return;
        }

        var (sent, reply) = await HandoverForwarder.SendAsync(_socketPath, _localMode ? null : _authKeyPath, client, request, PassOnTimeout).ConfigureAwait(false);
        if (!sent) await RefuseUpgradingAsync(client, request, ct).ConfigureAwait(false);
        else if (reply is null || request.IsNotification) return; // it may have been done: a "not done" would be a guess
        else if (reply.Error is { } error) await client.WriteErrorAsync(request.Id, error.Code, error.Message, error.Data, ct).ConfigureAwait(false);
        else await client.WriteResponseAsync(request.Id, reply.Result, ct).ConfigureAwait(false);
    }

    private static Task RefuseUpgradingAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, UpgradingMessage, new { reason = UpgradingReason }, ct);
}
