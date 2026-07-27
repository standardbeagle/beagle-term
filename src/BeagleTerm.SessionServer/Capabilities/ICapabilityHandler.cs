using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// An RPC handler that also advertises a capability on the plane. The
/// <see cref="CapabilityCatalog"/> probes <see cref="IsAvailableAsync"/> to decide whether
/// the capability is offered to a connecting GUI. Feature handlers (file tree, git, db)
/// derive from <see cref="CapabilityHandler"/>; none exist yet (Phase 1 is scaffold only).
/// </summary>
internal interface ICapabilityHandler : IRpcHandler
{
    /// <summary>Stable capability id (see <c>BeagleTerm.Capabilities.CapabilityIds</c>).</summary>
    string CapabilityId { get; }

    /// <summary>Contract version of this capability's DTOs.</summary>
    int Version { get; }

    CapabilityDetails? Details { get; }

    /// <summary>
    /// True iff this capability's preconditions hold on the current host
    /// (e.g. <c>git</c> on PATH, a DB driver present). Probed per <c>capabilities.list</c>.
    /// </summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken);
}
