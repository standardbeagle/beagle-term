using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="BeagleTerm.SessionServer.ClientPlaces.MaxCalls"/> is how many programs may be connected to ask
/// for something. Read fresh on every access (not cached at process start) so a harness can flip
/// <c>BEAGLE_MAX_CLIENTS</c> per test, which is also what these pin.
/// </summary>
[Collection("ProcessEnvironment")] // mutates BEAGLE_MAX_CLIENTS
public sealed class ClientCapacityConfigTests : IDisposable
{
    private readonly string? _prior = Environment.GetEnvironmentVariable("BEAGLE_MAX_CLIENTS");

    public void Dispose() => Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", _prior);

    [Fact]
    public void DefaultsTo32WhenUnset()
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", null);
        Assert.Equal(32, BeagleTerm.SessionServer.ClientPlaces.MaxCalls);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("not-a-number")]
    [InlineData("")]
    public void FallsBackTo32OnAnInvalidValue(string raw)
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", raw);
        Assert.Equal(32, BeagleTerm.SessionServer.ClientPlaces.MaxCalls);
    }

    [Fact]
    public void HonoursAConfiguredOverride()
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", "64");
        Assert.Equal(64, BeagleTerm.SessionServer.ClientPlaces.MaxCalls);
    }
}
