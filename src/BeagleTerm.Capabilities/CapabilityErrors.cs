using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Typed error contract for the capability plane. Calling a capability the host does not
/// advertise must fail fast with <see cref="CapabilityUnavailable"/> — there is no silent
/// fallback or dummy data (fail-fast rule). Phase 1 defines the contract; feature handlers
/// in later phases raise it.
/// </summary>
public static class CapabilityErrors
{
    /// <summary>
    /// JSON-RPC error code returned when a capability is invoked on a host where its
    /// preconditions do not hold. Sits in the JSON-RPC server-error reserved range.
    /// </summary>
    public const int CapabilityUnavailable = -32010;
    public const int CapabilityUnavailableCode = CapabilityUnavailable;

    /// <summary>Builds the standard message for an unavailable capability.</summary>
    public static string UnavailableMessage(string capabilityId) =>
        $"Capability '{capabilityId}' is not available on this host.";
}

public static class CapabilityUnavailableReasons
{
    public const string NotAdvertised = "notAdvertised";
    public const string PreconditionsNotMet = "preconditionsNotMet";
}

public sealed record CapabilityUnavailable
{
    [JsonConstructor]
    public CapabilityUnavailable(string capabilityId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityId);
        if (reason is not (CapabilityUnavailableReasons.NotAdvertised or CapabilityUnavailableReasons.PreconditionsNotMet))
            throw new ArgumentException("Unavailable reason is not allowlisted.", nameof(reason));
        CapabilityId = capabilityId;
        Reason = reason;
    }

    [System.Text.Json.Serialization.JsonPropertyName("capabilityId")]
    public string CapabilityId { get; }

    [System.Text.Json.Serialization.JsonPropertyName("reason")]
    public string Reason { get; }
}
