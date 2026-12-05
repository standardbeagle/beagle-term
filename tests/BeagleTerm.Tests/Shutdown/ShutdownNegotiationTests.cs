using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Shutdown;

/// <summary>The window's half of a replacement: it waits for the DAEMON's go-ahead, and only a cancelled plan stops it.</summary>
public sealed class ShutdownNegotiationTests
{
    private static JsonRpcResponse Ok(string json) => new(1, JsonDocument.Parse(json).RootElement.Clone(), null);
    private static JsonRpcResponse Err() => new(1, null, new JsonRpcError(-32601, "Method not found"));

    private sealed class Daemon(params JsonRpcResponse[] answers)
    {
        public readonly List<string> Methods = [];
        private int _next;
        public Task<JsonRpcResponse> Send(string method, object? args, CancellationToken ct)
        {
            Methods.Add(method);
            return Task.FromResult(answers[Math.Min(_next++, answers.Length - 1)]);
        }
    }

    private static async Task<bool> Run(Daemon d, FakeTimeProvider time)
    {
        var task = ShutdownNegotiation.WaitForGoAheadAsync(d.Send, "newer build", TimeSpan.FromSeconds(1), null, CancellationToken.None, time);
        for (var i = 0; i < 200 && !task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }
        return await task.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AnOlderDaemonThatDoesNotKnowTheMethod_IsReplacedAtOnce()
    {
        var d = new Daemon(Err());
        Assert.True(await Run(d, new FakeTimeProvider()));
        Assert.Equal(["server.announceShutdown"], d.Methods);
    }

    [Fact]
    public async Task APlanThatProceedsImmediately_GoesAheadWithoutPolling()
    {
        var d = new Daemon(Ok("""{"pending":false,"proceeding":true,"remainingMs":0}"""));
        Assert.True(await Run(d, new FakeTimeProvider()));
        Assert.Single(d.Methods);
    }

    [Fact]
    public async Task APendingPlan_IsWaitedOn_UntilTheDaemonSaysItIsProceeding()
    {
        var d = new Daemon(
            Ok("""{"pending":true,"remainingMs":30000}"""),
            Ok("""{"pending":true,"plan":{"remainingMs":20000}}"""),
            Ok("""{"pending":false,"proceeding":true,"plan":{"state":"proceeding"}}"""));
        Assert.True(await Run(d, new FakeTimeProvider()));
        Assert.Equal(["server.announceShutdown", "server.shutdownStatus", "server.shutdownStatus"], d.Methods);
    }

    [Fact]
    public async Task APlanTheUserCancelled_KeepsTheOldServer()
    {
        var d = new Daemon(
            Ok("""{"pending":true,"remainingMs":30000}"""),
            Ok("""{"pending":true,"plan":{"remainingMs":20000}}"""),
            Ok("""{"pending":false,"proceeding":false}"""));
        Assert.False(await Run(d, new FakeTimeProvider()));
    }

    [Fact]
    public async Task ADaemonThatStopsAnswering_DoesNotHoldTheReplacementHostage()
    {
        var d = new Daemon(Ok("""{"pending":true,"remainingMs":30000}"""), Err());
        Assert.True(await Run(d, new FakeTimeProvider()));
    }
}
