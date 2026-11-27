using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// One entry in a <see cref="CapabilitiesListResponse"/>: a capability the server knows
/// about, its contract version, and whether its preconditions currently hold on this host.
/// An unavailable capability (<see cref="Available"/> = false) is greyed in the UI, never
/// silently substituted.
/// </summary>
public sealed record CapabilityDescriptor(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("details")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapabilityDetails? Details = null);

/// <summary>
/// Capability-specific detail. Each member belongs to one capability and is absent for the rest:
/// <see cref="Drivers"/> for <c>db</c>, <see cref="Providers"/> for <c>codeintel</c> (every configured
/// provider in selection order, with what it implements, so a client can feature-detect).
/// </summary>
public sealed record CapabilityDetails(
    [property: JsonPropertyName("drivers")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DbDriverAdvertisement>? Drivers = null,
    [property: JsonPropertyName("providers")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CodeIntelProviderDescriptor>? Providers = null);

public sealed record DbDriverAdvertisement
{
    [JsonConstructor]
    public DbDriverAdvertisement(string id, IReadOnlyList<string> accessModes)
    {
        if (!string.Equals(id, DbDrivers.Sqlite, StringComparison.Ordinal))
            throw new ArgumentException("Only the sqlite driver may be advertised.", nameof(id));
        ArgumentNullException.ThrowIfNull(accessModes);
        if (accessModes.Count != 1 || accessModes[0] != DbAccessModes.ReadOnly)
            throw new ArgumentException("Only read-only access may be advertised.", nameof(accessModes));
        Id = id;
        AccessModes = accessModes.ToArray();
    }

    [JsonPropertyName("id")] public string Id { get; }
    [JsonPropertyName("accessModes")] public IReadOnlyList<string> AccessModes { get; }
}
