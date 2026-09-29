using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="BeagleTerm.SessionServer.SessionServer.MaxClients"/> governs the accept loop's
/// client cap, previously a bare hardcoded 16 with no override and no log line when it was hit.
/// Read fresh on every access (not cached at process start) so a harness can flip
/// <c>BEAGLE_MAX_CLIENTS</c> per test, which is also what these pin.
/// </summary>
[Collection("ProcessEnvironment")] // mutates BEAGLE_MAX_CLIENTS
public sealed class ClientCapacityConfigTests : IDisposable
{
    private readonly string? _prior = Environment.GetEnvironmentVariable("BEAGLE_MAX_CLIENTS");

    public void Dispose() => Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", _prior);

    [Fact]
    public void DefaultsTo16WhenUnset()
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", null);
        Assert.Equal(16, BeagleTerm.SessionServer.SessionServer.MaxClients);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("not-a-number")]
    [InlineData("")]
    public void FallsBackTo16OnAnInvalidValue(string raw)
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", raw);
        Assert.Equal(16, BeagleTerm.SessionServer.SessionServer.MaxClients);
    }

    [Fact]
    public void HonoursAConfiguredOverride()
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", "64");
        Assert.Equal(64, BeagleTerm.SessionServer.SessionServer.MaxClients);
    }
}
