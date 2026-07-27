using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// xUnit class fixture that starts a single in-process SessionServer and exposes the
/// bridge for all test methods in the class. This avoids repeated PowerShell runspace
/// initializations (each cold-start takes ~2-3 s) while still giving each class a
/// fresh server instance so tests in different classes remain isolated.
/// </summary>
public sealed class InProcessServerClassFixture : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    public ISessionBridge Bridge { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        (_server, Bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_server != null) await _server.DisposeAsync();
    }
}
