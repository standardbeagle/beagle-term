using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>The gate every request of a live upgrade goes through, and the table that says which rule a request has.</summary>
public sealed class HandoverGateTests
{
    private readonly HandoverGate _gate = new();
    private int _served, _passedOn;

    private Task Run(HandoverRule rule, Func<Task>? serve = null) => _gate.RunAsync(rule, "m",
        serve ?? (() => { Interlocked.Increment(ref _served); return Task.CompletedTask; }),
        () => { Interlocked.Increment(ref _passedOn); return Task.CompletedTask; });

    private static Task Within(Task task) => task.WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task Open_ServesEverything()
    {
        foreach (var rule in Enum.GetValues<HandoverRule>()) await Within(Run(rule));
        Assert.Equal((Enum.GetValues<HandoverRule>().Length, 0), (_served, _passedOn));
    }

    [Fact]
    public async Task Closed_ServesWhatChangesNothing_AndHoldsTheRest_UntilItIsPassedOn()
    {
        Assert.Empty(await _gate.CloseAsync(TestTimeouts.Hang));
        await Within(Run(HandoverRule.Here));
        var held = Enum.GetValues<HandoverRule>().Where(r => r != HandoverRule.Here).Select(r => Run(r)).ToArray();
        Assert.All(held, h => Assert.False(h.IsCompleted));
        Assert.Equal((1, held.Length, held.Length), (_served, _gate.Unsettled, _gate.HeldSinceClose));

        _gate.PassOn();
        await Within(Task.WhenAll(held));
        Assert.True(await _gate.SettledAsync(TestTimeouts.Hang));
        await Within(Run(HandoverRule.PassOn)); // and what still comes
        Assert.Equal((1, held.Length + 1), (_served, _passedOn));
    }

    [Fact]
    public async Task Reopened_ServesWhatWaited_Once()
    {
        await _gate.CloseAsync(TestTimeouts.Hang);
        var held = Run(HandoverRule.PassOn);
        _gate.Reopen();
        await Within(held);
        Assert.Equal((1, 0, 0), (_served, _passedOn, _gate.Unsettled));
    }

    [Fact]
    public async Task Closing_WaitsForTheRequestUnderWay()
    {
        var work = new TaskCompletionSource();
        var running = Run(HandoverRule.PassOn, () => work.Task);
        var closing = _gate.CloseAsync(TestTimeouts.Hang);
        Assert.False(closing.IsCompleted);
        work.SetResult();
        Assert.Empty(await closing);
        await Within(running);
    }

    /// <summary>A change that does not finish stops the hand-over. A start, or one that takes as long as a person does, does not.</summary>
    [Theory]
    [InlineData((int)HandoverRule.PassOn, true)]
    [InlineData((int)HandoverRule.StartThere, false)]
    [InlineData((int)HandoverRule.PassOnUnwaited, false)]
    [InlineData((int)HandoverRule.AskAgain, false)]
    public async Task Closing_NamesWhatDidNotFinishInTime(int rule, bool named)
    {
        var work = new TaskCompletionSource();
        var running = Run((HandoverRule)rule, () => work.Task);
        Assert.Equal(named ? ["m"] : [], await _gate.CloseAsync(TimeSpan.FromMilliseconds(20)));
        work.SetResult();
        await Within(running);
    }

    [Fact]
    public async Task AFailedRequest_DoesNotHoldTheNextHandOver()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(HandoverRule.PassOn, () => throw new InvalidOperationException()));
        Assert.Empty(await _gate.CloseAsync(TestTimeouts.Hang));
    }

    /// <summary>A new method says here what a live upgrade does with it, while the question is cheap.</summary>
    [Fact]
    public async Task EveryRegisteredMethodHasARule()
    {
        var server = IsolatedDaemon.Create();
        try
        {
            var registered = server.RegisteredWork().ToDictionary(m => m.Key, m => m.Value);
            var missing = registered.Where(m => !HandoverPolicy.IsListed(m.Key, m.Value)).Select(m => m.Key).Order().ToArray();
            Assert.True(missing.Length == 0, "methods no list in HandoverPolicy names (does it change what a successor takes over?): " + string.Join(", ", missing));
            var stale = HandoverPolicy.Named.Where(m => !registered.ContainsKey(m)).Order().ToArray();
            Assert.True(stale.Length == 0, "HandoverPolicy names methods nobody serves: " + string.Join(", ", stale));
            var twice = HandoverPolicy.Named.GroupBy(m => m).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
            Assert.True(twice.Length == 0, "HandoverPolicy names methods twice: " + string.Join(", ", twice));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("msg.recv", "{}", true, (int)HandoverRule.AskAgain)]
    [InlineData("msg.recv", """{"peek":true}""", true, (int)HandoverRule.Here)]
    [InlineData("msg.send", """{"mode":"typed"}""", true, (int)HandoverRule.PassOnUnwaited)]
    [InlineData("msg.send", "{}", true, (int)HandoverRule.PassOn)]
    [InlineData("process.transcript", "{}", true, (int)HandoverRule.Here)]
    [InlineData("process.transcript", """{"forget":true}""", true, (int)HandoverRule.PassOn)]
    [InlineData("fleet.release", "{}", true, (int)HandoverRule.PassOn)]
    [InlineData("fleet.release", "{}", false, (int)HandoverRule.Here)]
    [InlineData("nobody.saidWhat", "{}", true, (int)HandoverRule.PassOn)]
    public void TheRuleOfARequest(string method, string parameters, bool ownsFleet, int rule)
    {
        var request = JsonRpcProtocol.TryParseRequest($$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{parameters}}}""")!;
        Assert.Equal((HandoverRule)rule, HandoverPolicy.RuleFor(request, RpcWork.Plumbing, ownsFleet));
    }
}
