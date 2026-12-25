using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What a live upgrade does with the fleet requests that reach the daemon handing over (docs/design/live-upgrade.md §5.6).</summary>
internal sealed partial class FleetRpcHandler
{
    /// <summary>
    /// Only the owner keeps the lease table; another daemon relays the request through a window, which is connected here
    /// and not yet to the successor. While it is not decided who owns it, this one may.
    /// </summary>
    internal override HandoverRule? HandoverRuleOf(JsonRpcRequest request)
    {
        var keepsTable = _table is not null && (_home.Owns || !_home.Decided.IsCompleted);
        return request.Method switch
        {
            // Written to files the successor reads once.
            "fleet.release" or "fleet.addResource" or "fleet.removeResource" => keepsTable ? HandoverRule.PassOn : HandoverRule.Here,
            // A lease is its terminal's, waited for on its connection.
            "fleet.lease" => keepsTable ? HandoverRule.AskAgain : HandoverRule.Here,
            // Repeated by every client that loses the connection.
            "fleet.renew" => keepsTable ? HandoverRule.HangUp : HandoverRule.Here,
            "fleet.reserve" => HandoverRule.AskAgain,
            // Reads, subscriptions, and the machines' own queues with this daemon's picture of them, which a successor starts
            // over: a hold ends with the daemon that placed it, and an over-use incident is found again under a new id.
            "fleet.status" or "fleet.resources" or "fleet.home" or "fleet.allocation" or "fleet.stats" or "fleet.leaseRows"
                or "fleet.hostRead" or "fleet.windowKey" or "fleet.forwardResult" or "fleet.subscribe" or "fleet.unsubscribe"
                or "fleet.unreserve" or "fleet.cancel" or "fleet.retry" or "fleet.startNow" or "fleet.prio" or "fleet.overuseReply" => HandoverRule.Here,
            _ => null,
        };
    }
}
