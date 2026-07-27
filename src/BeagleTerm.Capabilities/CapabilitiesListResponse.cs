using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Response to <see cref="CapabilityMethods.List"/>: the full set of capabilities the
/// host advertises. Empty during Phase 1 (no feature handlers registered yet).
/// </summary>
public sealed record CapabilitiesListResponse(
    [property: JsonPropertyName("capabilities")] IReadOnlyList<CapabilityDescriptor> Capabilities)
{
    /// <summary>An advertisement with no capabilities — the Phase 1 baseline.</summary>
    public static CapabilitiesListResponse Empty { get; } =
        new(Array.Empty<CapabilityDescriptor>());
}
