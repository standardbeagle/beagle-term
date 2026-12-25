using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// A server whose places for programs are all taken says so in the answer to the request, having done nothing, and
/// still takes the user's window and a program that waits (<see cref="SessionServer.ClientPlaces"/>).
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

    private static async Task<JsonElement> AskAsync(System.Net.Sockets.NetworkStream stream, string method, object? args = null)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        await using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(1, method, args));
        while (await reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang) is { } line)
        {
            var answer = JsonDocument.Parse(line).RootElement;
            if (answer.TryGetProperty("id", out _)) return answer; // not a heartbeat
        }
        throw new IOException("the connection ended before the answer");
    }

    // `health` would not do: it is answered on a full server too.
    private static async Task AssertServedAsync(System.Net.Sockets.NetworkStream stream) =>
        Assert.True((await AskAsync(stream, "operation.list")).TryGetProperty("result", out _));

    [Fact]
    public async Task WithEveryProgramPlaceTaken_AProgramIsToldWhy_AndTheWindowGetsIn()
    {
        await using var first = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        await AssertServedAsync(first);
        await using var second = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        await AssertServedAsync(second);

        await using var third = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        var refused = (await AskAsync(third, "operation.list")).GetProperty("error");
        Assert.Contains("session server is full", refused.GetProperty("message").GetString());
        Assert.Equal("server-full", refused.GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(2, refused.GetProperty("data").GetProperty("limit").GetInt32());
        // Then it is closed: a clean end, not a hang and not a reset that loses the answer.
        using (var rest = new StreamReader(third, leaveOpen: true))
            Assert.Null(await rest.ReadLineAsync().WaitAsync(TestTimeouts.Hang));

        await using var probe = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        Assert.Equal("ok", (await AskAsync(probe, "health")).GetProperty("result").GetProperty("status").GetString());

        await using var window = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        var places = (await AskAsync(window, "health", new { place = "window" })).GetProperty("result").GetProperty("places");
        Assert.Equal(1, places.GetProperty("windows").GetInt32());
        Assert.Equal(2, places.GetProperty("calls").GetInt32());

        await using var waiter = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        Assert.False((await AskAsync(waiter, "events.subscribe")).TryGetProperty("error", out _));

        await AssertServedAsync(first);
    }

    /// <summary>A killed <c>bctl op wait</c>: its request used to run on, and hold its slot, until the run it waited for ended.</summary>
    [Fact]
    public async Task AWaitEndsWithItsConnection()
    {
        await using var starter = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        var managers = await AskAsync(starter, "sm.connect", new { });
        var manager = managers.GetProperty("result").GetProperty("sessionManagerId").GetString();
        var spawned = await AskAsync(starter, "process.spawn", new
        {
            sessionManagerId = manager, usePty = false,
            command = OperatingSystem.IsWindows() ? "ping" : "sleep",
            args = OperatingSystem.IsWindows() ? new[] { "-n", "600", "127.0.0.1" } : ["600"],
        });
        var process = spawned.GetProperty("result").GetProperty("processId").GetString();

        await using (var waiter = await UdsTestClient.ConnectAsync(_server.LocalSocketPath))
        {
            await using var writer = new StreamWriter(waiter, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(2, "process.waitActivity", new { processId = process, until = "exited" }));
            await UntilWaitSlotsHeldAsync(1);
        }

        await UntilWaitSlotsHeldAsync(0);
    }

    private async Task UntilWaitSlotsHeldAsync(int held)
    {
        using var bound = new CancellationTokenSource(TestTimeouts.Hang);
        while (_server.WaitSlotsHeldForTest != held)
            await Task.Delay(20, bound.Token);
    }

    [Fact]
    public async Task AProgramThatLeaves_GivesItsPlaceBack()
    {
        await using var stays = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        await AssertServedAsync(stays);
        await using (var leaves = await UdsTestClient.ConnectAsync(_server.LocalSocketPath))
            await AssertServedAsync(leaves);

        using (var bound = new CancellationTokenSource(TestTimeouts.Hang))
            while (_server.PlacesForTest.Held(SessionServer.PlaceKind.Call) != 1) await Task.Delay(20, bound.Token);
        await using var next = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        await AssertServedAsync(next);
    }
}
