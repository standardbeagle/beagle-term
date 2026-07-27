using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>Typed response from <see cref="GitCapabilityMethods.Version"/>.</summary>
public sealed record GitVersionResponse(
    [property: JsonPropertyName("version")] string Version);
