using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Thin base for capability handlers: a <see cref="RpcHandlerBase"/> that also carries a
/// capability id + version and a precondition probe. Concrete handlers register their RPC
/// methods in their constructor (via <see cref="RpcHandlerBase.Register"/>) and override
/// <see cref="IsAvailableAsync"/> when availability is host-dependent. The handler signature
/// stays <c>Task Handle*(ServerClient, JsonRpcRequest, CancellationToken)</c>.
/// </summary>
internal abstract class CapabilityHandler : RpcHandlerBase, ICapabilityHandler
{
    /// <inheritdoc />
    public abstract string CapabilityId { get; }

    /// <inheritdoc />
    public virtual int Version => 1;

    public virtual CapabilityDetails? Details => null;

    /// <inheritdoc />
    /// <remarks>Defaults to always-available; host-conditional capabilities override.</remarks>
    public virtual Task<bool> IsAvailableAsync(CancellationToken cancellationToken) =>
        Task.FromResult(true);
}
