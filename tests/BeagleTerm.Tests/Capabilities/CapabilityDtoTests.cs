using System.Text.Json;
using BeagleTerm.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Phase 1 DoD: capability DTOs serialize round-trip on the wire. Locks the camelCase
/// property names the GUI and SessionServer both depend on.
/// </summary>
public class CapabilityDtoTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public void CapabilityDescriptor_RoundTrips()
    {
        var original = new CapabilityDescriptor(CapabilityIds.FileTree, 2, Available: true);

        var json = JsonSerializer.Serialize(original, Options);
        var restored = JsonSerializer.Deserialize<CapabilityDescriptor>(json, Options);

        Assert.Equal(original, restored);
        Assert.Null(restored!.Details);
    }

    [Fact]
    public void CapabilityDescriptor_UsesCamelCaseWireNames()
    {
        var json = JsonSerializer.Serialize(
            new CapabilityDescriptor(CapabilityIds.Git, 1, Available: false), Options);

        Assert.Contains("\"id\":", json);
        Assert.Contains("\"version\":", json);
        Assert.Contains("\"available\":", json);
    }

    [Fact]
    public void CapabilitiesListResponse_RoundTrips_WithEntries()
    {
        var original = new CapabilitiesListResponse(new[]
        {
            new CapabilityDescriptor(CapabilityIds.FileTree, 1, Available: true),
            new CapabilityDescriptor(CapabilityIds.Database, 3, Available: false)
        });

        var json = JsonSerializer.Serialize(original, Options);
        var restored = JsonSerializer.Deserialize<CapabilitiesListResponse>(json, Options);

        Assert.NotNull(restored);
        Assert.Equal(2, restored!.Capabilities.Count);
        Assert.Equal(original.Capabilities[0], restored.Capabilities[0]);
        Assert.Equal(original.Capabilities[1], restored.Capabilities[1]);
    }

    [Fact]
    public void CapabilitiesListResponse_Empty_RoundTripsToEmptyList()
    {
        var json = JsonSerializer.Serialize(CapabilitiesListResponse.Empty, Options);
        var restored = JsonSerializer.Deserialize<CapabilitiesListResponse>(json, Options);

        Assert.NotNull(restored);
        Assert.Empty(restored!.Capabilities);
    }

    [Fact]
    public void GitVersionResponse_RoundTrips_WithStableWireName()
    {
        var original = new GitVersionResponse("git version 2.51.0");

        var json = JsonSerializer.Serialize(original, Options);
        var restored = JsonSerializer.Deserialize<GitVersionResponse>(json, Options);

        Assert.Contains("\"version\":", json);
        Assert.Equal(original, restored);
    }
}
