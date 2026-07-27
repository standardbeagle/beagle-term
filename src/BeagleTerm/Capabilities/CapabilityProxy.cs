using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Capabilities;

/// <summary>
/// GUI-side thin forwarder for the capability plane. Sends a typed capability request over
/// a session's <see cref="ISessionBridge"/> and returns the typed response — no parsing or
/// feature logic lives here (that belongs to the server handler). Phase 1 exposes only the
/// negotiation call (<see cref="ListAsync"/>); feature proxies are added in later phases.
/// </summary>
internal sealed class CapabilityProxy
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ISessionBridge _bridge;

    public CapabilityProxy(ISessionBridge bridge) => _bridge = bridge;

    /// <summary>
    /// Negotiates the host's advertised capability set. Returns
    /// <see cref="CapabilitiesListResponse.Empty"/> on error so callers grey out every
    /// feature rather than guessing — fail-fast, no fabricated capabilities.
    /// </summary>
    public async Task<CapabilitiesListResponse> ListAsync(CancellationToken cancellationToken = default)
    {
        var response = await _bridge.SendRequestAsync(CapabilityMethods.List, null, cancellationToken);
        if (response.IsError || response.Result is not { } result)
            return CapabilitiesListResponse.Empty;

        return result.Deserialize<CapabilitiesListResponse>(Options) ?? CapabilitiesListResponse.Empty;
    }
}
