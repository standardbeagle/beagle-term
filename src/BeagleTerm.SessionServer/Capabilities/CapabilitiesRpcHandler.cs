using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Handles the plane-level <c>capabilities.*</c> methods. <c>capabilities.list</c> returns
/// the host's advertised capability set (empty in Phase 1). This is the negotiation entry
/// point the GUI calls on <c>sm.connect</c> success.
/// </summary>
internal sealed class CapabilitiesRpcHandler : RpcHandlerBase
{
    private readonly CapabilityCatalog _catalog;

    public CapabilitiesRpcHandler(CapabilityCatalog catalog)
    {
        _catalog = catalog;
        Register(CapabilityMethods.List, RpcWork.Plumbing, HandleList);
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var response = await _catalog.ListAsync(cancellationToken);
        await client.WriteResponseAsync(request.Id, response, cancellationToken);
    }
}
