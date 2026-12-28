using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>The gate every request of a live upgrade goes through, and the table that says which rule a request has.</summary>
public sealed class HandoverGateTests
{
    private HandoverGate _gate = new() { KeyWait = TestTimeouts.Hang };
    private int _served, _passedOn, _tooLong;

    private Task Run(HandoverRule rule, Func<Task>? serve = null) => _gate.RunAsync(rule, "m",
        serve ?? (() => { Interlocked.Increment(ref _served); return Task.CompletedTask; }),
        () => { Interlocked.Increment(ref _passedOn); return Task.CompletedTask; },
        () => { Interlocked.Increment(ref _tooLong); return Task.CompletedTask; });

    private static Task Within(Task task) => task.WaitAsync(TestTimeouts.Hang);

    /// <summary>
    /// The donor's exit is waited for before what it cut off comes back. In a container whose first process collects nobody
    /// its entry stays for good: that one has exited. One that runs has not.
    /// </summary>
    [SkippableFact]
    public async Task ADonorNobodyCollects_HasExited()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "an exited process keeps its entry only on Unix");
        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("sleep 0 & echo $!; exec sleep 600");
        using var parent = System.Diagnostics.Process.Start(start)!;
        try
        {
            var child = int.Parse((await parent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!, System.Globalization.CultureInfo.InvariantCulture);
            await Within(LiveUpgradeAdopter.WaitForExitAsync(child, Timeout.InfiniteTimeSpan));
            var running = LiveUpgradeAdopter.WaitForExitAsync(parent.Id, Timeout.InfiniteTimeSpan);
            Assert.False(running.IsCompleted);
            parent.Kill();
            await Within(running);
        }
        finally
        {
            if (!parent.HasExited) parent.Kill();
        }
    }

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
        HandoverRule[] here = [HandoverRule.Here, HandoverRule.HereThenPassOn, HandoverRule.HereThenHangUp, HandoverRule.HereUntilDescribed];
        foreach (var rule in here) await Within(Run(rule));
        var held = Enum.GetValues<HandoverRule>().Except(here).Select(r => Run(r)).ToArray();
        Assert.All(held, h => Assert.False(h.IsCompleted));
        Assert.Equal((here.Length, held.Length, held.Length), (_served, _gate.Unsettled, _gate.HeldSinceClose));

        _gate.PassOn();
        await Within(Task.WhenAll(held));
        Assert.True(await _gate.SettledAsync(TestTimeouts.Hang));
        await Within(Run(HandoverRule.PassOn)); // and what still comes
        Assert.Equal((here.Length, held.Length + 1), (_served, _passedOn));
    }

    /// <summary>What was typed before the terminals are forgotten is written first; what is typed from then on is the successor's.</summary>
    [Fact]
    public async Task LettingGo_WaitsForWhatIsBeingTyped_AndHoldsWhatIsTypedNext()
    {
        await _gate.CloseAsync(TestTimeouts.Hang);
        var writing = new TaskCompletionSource();
        var typed = Run(HandoverRule.HereThenPassOn, () => writing.Task);
        var lettingGo = _gate.LetGoAsync(TestTimeouts.Hang);
        var next = Run(HandoverRule.HereThenPassOn);
        await Within(Run(HandoverRule.Here));
        Assert.False(lettingGo.IsCompleted);
        Assert.False(next.IsCompleted);

        writing.SetResult();
        Assert.True(await lettingGo);
        await Within(typed);
        _gate.PassOn();
        await Within(next);
        Assert.Equal((1, 1), (_served, _passedOn));
    }

    /// <summary>The numbers taken are described with the terminals: a numbered key is written before that, or by the daemon that serves next.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Describing_WaitsForTheNumberedKeyBeingTyped_AndHoldsTheNext(bool upgraded)
    {
        await _gate.CloseAsync(TestTimeouts.Hang);
        var writing = new TaskCompletionSource();
        var typed = Run(HandoverRule.HereUntilDescribed, () => writing.Task);
        var describing = _gate.DescribingAsync(TestTimeouts.Hang);
        var next = Run(HandoverRule.HereUntilDescribed);
        await Within(Run(HandoverRule.HereThenPassOn)); // input without a number never waits for this
        Assert.False(describing.IsCompleted);
        writing.SetResult();
        Assert.True(await describing);
        await Within(typed);
        Assert.False(next.IsCompleted);

        if (upgraded) _gate.PassOn();
        else _gate.Reopen();
        await Within(next);
        // Besides the key that was being typed, which counts itself nowhere.
        Assert.Equal(upgraded ? (1, 1) : (2, 0), (_served, _passedOn));
    }

    /// <summary>A successor that never starts must not have an old key typed minutes later: its window is told, and asks the user.</summary>
    [Fact]
    public async Task ANumberedKeyThatWaitsTooLong_IsRefused_AndNeverServed()
    {
        _gate = new HandoverGate { KeyWait = TimeSpan.FromMilliseconds(20) };
        await _gate.CloseAsync(TestTimeouts.Hang);
        Assert.True(await _gate.DescribingAsync(TestTimeouts.Hang));
        for (var i = 0; i < 2; i++) await Within(Run(HandoverRule.HereUntilDescribed));
        _gate.Reopen();
        Assert.Equal((0, 0, 2, 0), (_served, _passedOn, _tooLong, _gate.Unsettled));
    }

    [Fact]
    public async Task LettingGo_DoesNotWaitForEver()
    {
        var writing = new TaskCompletionSource();
        var typed = Run(HandoverRule.HereThenPassOn, () => writing.Task);
        Assert.False(await _gate.LetGoAsync(TimeSpan.FromMilliseconds(20)));
        writing.SetResult();
        await Within(typed);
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

    /// <summary>What the next try waits for is what stopped this one, however busy the daemon is meanwhile.</summary>
    [Fact]
    public async Task TheOverdueRequests_AreWaitedFor_AndNoOthers()
    {
        TaskCompletionSource late = new(), other = new();
        var running = Run(HandoverRule.PassOn, () => late.Task);
        Assert.Equal(["m"], await _gate.CloseAsync(TimeSpan.FromMilliseconds(20)));
        _gate.Reopen();
        var since = Run(HandoverRule.PassOn, () => other.Task);
        Assert.False(await _gate.OverdueDoneAsync(TimeSpan.FromMilliseconds(20)));
        late.SetResult();
        Assert.True(await _gate.OverdueDoneAsync(TestTimeouts.Hang));
        other.SetResult();
        await Within(Task.WhenAll(running, since));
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
            var missing = registered.Where(m => !HandoverPolicy.IsListed(m.Key, m.Value)
                && server.HandlerFor(m.Key)?.HandoverRuleOf(new JsonRpcRequest(1, m.Key, null)) is null).Select(m => m.Key).Order().ToArray();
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
    [InlineData("msg.recv", "{}", (int)HandoverRule.AskAgain)]
    [InlineData("msg.recv", """{"peek":true}""", (int)HandoverRule.Here)]
    [InlineData("msg.send", """{"mode":"typed"}""", (int)HandoverRule.PassOnUnwaited)]
    [InlineData("msg.send", """{"to":"host/%1"}""", (int)HandoverRule.PassOnUnwaited)]
    [InlineData("msg.send", "{}", (int)HandoverRule.PassOn)]
    [InlineData("process.transcript", "{}", (int)HandoverRule.HereThenHangUp)]
    [InlineData("process.input", "{}", (int)HandoverRule.HereThenPassOn)]
    [InlineData("process.input", """{"typed":{"run":1,"seq":1}}""", (int)HandoverRule.HereUntilDescribed)]
    [InlineData("process.typing", "{}", (int)HandoverRule.HereThenPassOn)]
    [InlineData("process.list", "{}", (int)HandoverRule.HereThenPassOn)]
    [InlineData("process.attach", "{}", (int)HandoverRule.HereThenHangUp)]
    [InlineData("sm.listProcesses", "{}", (int)HandoverRule.HereThenHangUp)]
    [InlineData("process.ackOutput", "{}", (int)HandoverRule.Here)]
    [InlineData("process.transcript", """{"forget":true}""", (int)HandoverRule.PassOn)]
    [InlineData("delivery.give", "{}", (int)HandoverRule.PassOn)]
    [InlineData("delivery.settle", "{}", (int)HandoverRule.PassOn)]
    [InlineData("delivery.given", "{}", (int)HandoverRule.Here)]
    [InlineData("secret.backup.configure", "{}", (int)HandoverRule.PassOnUnwaited)]
    [InlineData("process.kill", "{}", (int)HandoverRule.PassOn)]
    [InlineData("process.kill", """{"force":"client-1"}""", (int)HandoverRule.PassOn)]
    [InlineData("process.kill", """{"force":"user"}""", (int)HandoverRule.AskAgain)]
    [InlineData("msg.send", """{"mode":"typed","force":["client-1","user"]}""", (int)HandoverRule.AskAgain)]
    [InlineData("server.replaceWithoutText", "{}", (int)HandoverRule.Here)]
    [InlineData("nobody.saidWhat", "{}", (int)HandoverRule.PassOn)]
    public void TheRuleOfARequest(string method, string parameters, int rule)
    {
        var request = JsonRpcProtocol.TryParseRequest($$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{parameters}}}""")!;
        Assert.Equal((HandoverRule)rule, HandoverPolicy.RuleFor(request, RpcWork.Plumbing));
    }
}
