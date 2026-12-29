using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every <c>bctl op start</c> and MCP <c>run_command</c> starts in one session, <c>bctl-cli</c>. The command that connected
/// it used to hold it for as long as it stayed connected, so one that waited for its operation kept every other start out
/// (tests/Statewalk/models/checked/shared-cli-session.kdl).
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SharedCliSessionTests : IAsyncLifetime
{
    private readonly Daemon _server = IsolatedDaemon.Create();
    private readonly List<DaemonWireClient> _clients = [];

    public Task InitializeAsync() => _server.StartLocalAsync();

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) await client.DisposeAsync();
        await _server.DisposeAsync();
    }

    private async Task<DaemonWireClient> NewClientAsync()
    {
        var client = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);
        _clients.Add(client);
        return client;
    }

    private async Task<DaemonWireClient> NewWindowAsync()
    {
        var window = await NewClientAsync();
        Result(await window.RequestAsync("desktop.subscribe", new { window = true }));
        return window;
    }

    private static Task<JsonElement> ConnectAsync(DaemonWireClient client) =>
        client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "bctl-cli" });

    private static JsonElement Result(JsonElement reply)
    {
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private static string ManagerOf(JsonElement reply) => Result(reply).GetProperty("sessionManagerId").GetString()!;

    /// <summary>What bctl sends for a start: connect without force, then spawn. Returns the operation's id.</summary>
    private static async Task<string> StartAsync(DaemonWireClient client, params string[] command)
    {
        var manager = ManagerOf(await ConnectAsync(client));
        var spawned = Result(await client.RequestAsync("process.spawn", new
        {
            sessionManagerId = manager, command = command[0], args = command[1..], cols = 80, rows = 24,
            jobControl = false, launch = "operation",
        }));
        return "op-" + spawned.GetProperty("processId").GetString();
    }

    private static void SkipIfNoUnixShell() =>
        Skip.IfNot(File.Exists("/bin/sh"), "Requires a real unix shell. Run on Linux or in WSL to exercise this test.");

    [SkippableFact]
    public async Task ACommandThatWaitsForItsOperation_KeepsNoOtherStartOut()
    {
        SkipIfNoUnixShell();
        var waiting = await NewClientAsync();
        var other = await NewClientAsync();
        var held = await StartAsync(waiting, "/bin/sh", "-c", "read line");
        var wait = waiting.Send("operation.wait", new { operationId = held });

        var second = await StartAsync(other, "/bin/sh", "-c", "true");

        Assert.True(Result(await other.RequestAsync("operation.wait", new { operationId = second })).GetProperty("done").GetBoolean());
        Assert.Null(waiting.TryFindReply(wait)); // the first was waiting all the while
        Result(await waiting.RequestAsync("operation.cancel", new { operationId = held }));
        Assert.True(Result(await waiting.AwaitReplyAsync(wait)).GetProperty("done").GetBoolean());
    }

    [Fact]
    public async Task TwoStartsAtOnce_BothGetTheOneSession()
    {
        var first = await NewClientAsync();
        var second = await NewClientAsync();

        var replies = await Task.WhenAll(ConnectAsync(first), ConnectAsync(second));

        Assert.Equal(ManagerOf(replies[0]), ManagerOf(replies[1]));
    }

    [Fact]
    public async Task TheSessionAWindowHolds_IsStillRefusedToACommand()
    {
        var window = await NewWindowAsync();
        var manager = ManagerOf(await ConnectAsync(window));

        var refused = await ConnectAsync(await NewClientAsync());

        Assert.True(refused.TryGetProperty("error", out var error), refused.GetRawText());
        Assert.Equal(OwnershipGuard.UserHeldMessage, error.GetProperty("message").GetString());
        Assert.Equal(manager, ManagerOf(await ConnectAsync(window)));
    }

    [Fact]
    public async Task AWindowThatComesBack_HoldsTheSessionFromItsFirstRequest()
    {
        ManagerOf(await ConnectAsync(await NewClientAsync()));
        // A new connection of the window's: nothing was subscribed on it yet, and the connect says what it is.
        var window = await NewClientAsync();
        ManagerOf(await window.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "bctl-cli", window = true }));

        var refused = await ConnectAsync(await NewClientAsync());

        Assert.True(refused.TryGetProperty("error", out var error), refused.GetRawText());
        Assert.Equal(OwnershipGuard.UserHeldMessage, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task AWindowThatAdoptedTheSession_KeepsItWhenItConnectsUnderTheKey()
    {
        var command = await NewClientAsync();
        var manager = ManagerOf(await ConnectAsync(command));
        await command.DisposeAsync();
        // It has not said yet that it is a window: what it adopted is its own all the same.
        var window = await NewClientAsync();
        Result(await window.RequestAsync("sm.attach", new { sessionManagerId = manager }));
        Assert.Equal(manager, ManagerOf(await ConnectAsync(window)));

        var refused = await ConnectAsync(await NewClientAsync());

        Assert.True(refused.TryGetProperty("error", out _), refused.GetRawText());
    }
}
