using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Past <c>BEAGLE_MAX_CLIENTS</c> the accept loop used to close a new socket with nothing sent
/// and nothing logged — the connecting side saw a bare disconnect indistinguishable from a
/// crashed daemon. This pins the replacement: the connection is told why before it is closed.
/// </summary>
[Trait("Category", "Integration")]
// Not IntegrationServer: this class builds its own server and never used the shared fixture, and
// that collection runs in parallel with everything else while this one mutates BEAGLE_MAX_CLIENTS.
[Collection("ProcessEnvironment")]
public class ClientCapacityTests : IAsyncLifetime
{
    private SessionServer.SessionServer _server = null!;
    private readonly string? _priorMaxClients = Environment.GetEnvironmentVariable("BEAGLE_MAX_CLIENTS");

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", "2");
        _server = new SessionServer.SessionServer(port: 9142);
        await _server.StartLocalAsync();
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("BEAGLE_MAX_CLIENTS", _priorMaxClients);
        await _server.DisposeAsync();
    }

    private static async Task AssertHealthyAsync(System.Net.Sockets.NetworkStream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        await using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(1, "health"));
        var line = await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(line);
        Assert.Equal("ok", JsonDocument.Parse(line!).RootElement.GetProperty("result").GetProperty("status").GetString());
    }

    [Fact]
    public async Task PastTheConfiguredCap_TheNewConnectionIsToldWhyThenClosed()
    {
        // Round-trip each of the first two so the server has definitely registered both before
        // the third connects -- otherwise the OS backlog can accept a connection before this
        // daemon's own accept loop has counted it.
        await using var first = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        await AssertHealthyAsync(first);
        await using var second = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        await AssertHealthyAsync(second);

        await using var third = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        using var thirdReader = new StreamReader(third, leaveOpen: true);

        var rejection = await thirdReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(rejection);
        var notification = JsonDocument.Parse(rejection!).RootElement;
        Assert.Equal("server.clientLimitReached", notification.GetProperty("method").GetString());
        Assert.Equal(2, notification.GetProperty("params").GetProperty("maxClients").GetInt32());

        // The socket is then closed -- the next read is a clean EOF, not a hang.
        var next = await thirdReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Null(next);

        // The two accepted clients are unaffected by the refusal of the third.
        await AssertHealthyAsync(first);
    }
}
