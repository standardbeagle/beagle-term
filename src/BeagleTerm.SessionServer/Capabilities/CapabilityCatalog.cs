using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Registry of capability handlers on this host. Handlers self-register their id + version;
/// <see cref="ListAsync"/> answers <c>capabilities.list</c> by probing each handler's
/// preconditions, so the advertised set reflects what actually works on this host.
/// Phase 1 registers nothing — the list is empty across local/WSL/SSH.
/// </summary>
internal sealed class CapabilityCatalog
{
    private readonly List<ICapabilityHandler> _handlers = new();

    /// <summary>Registers a capability handler. Call once per handler at server startup.</summary>
    public void Register(ICapabilityHandler handler) => _handlers.Add(handler);

    /// <summary>
    /// Builds the advertised capability set by probing each registered handler's
    /// preconditions. A probe that throws is treated as unavailable rather than failing
    /// the whole negotiation.
    /// </summary>
    public async Task<CapabilitiesListResponse> ListAsync(CancellationToken cancellationToken)
    {
        if (_handlers.Count == 0)
            return CapabilitiesListResponse.Empty;

        var descriptors = new List<CapabilityDescriptor>(_handlers.Count);
        foreach (var handler in _handlers)
        {
            bool available;
            try
            {
                available = await handler.IsAvailableAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                available = false;
            }

            descriptors.Add(new CapabilityDescriptor(handler.CapabilityId, handler.Version, available, handler.Details));
        }

        return new CapabilitiesListResponse(descriptors);
    }
}
