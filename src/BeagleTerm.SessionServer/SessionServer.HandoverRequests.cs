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

    /// <summary>How long the successor gets to answer a request passed on to it, and this daemon waits for those answers before it stops.</summary>
    internal static readonly TimeSpan PassOnTimeout = TimeSpan.FromSeconds(10);

    internal const string UpgradingReason = "upgrading";
    private const string UpgradingMessage = "This host's session server is handing over to a newer one and did not do this; ask again in a few seconds";

    /// <summary>Test seam: the gate requests wait at during a hand-over.</summary>
    internal HandoverGate HandoverGateForTests => _handoverGate;

    /// <summary>Test seam: runs while requests wait, before anything is described.</summary>
    internal Func<Task>? WhileRequestsWaitForTests { get; set; }

    private HandoverRule HandoverRuleOf(JsonRpcRequest request) =>
        HandoverPolicy.RuleFor(request, WorkOf(request.Method), HandlerFor(request.Method)?.HandoverRuleOf(request));

    /// <summary>The successor serves now: what becomes of a request this daemon took and did not act on.</summary>
    private async Task PassOnAsync(ServerClient client, JsonRpcRequest request, HandoverRule rule, CancellationToken ct)
    {
        switch (rule)
        {
            case HandoverRule.HangUp:
                // No answer is the answer: the connection ends with this daemon, in a moment, and the client asks the next one.
                return;
            case HandoverRule.AskAgain:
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
