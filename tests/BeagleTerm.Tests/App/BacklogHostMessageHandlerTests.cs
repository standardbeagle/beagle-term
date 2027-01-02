using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Which host an item runs on (<c>plan:fit</c>, <c>plan:rehost</c>), through the window's real handler and the real backlogs of two
/// hosts, in memory. The hand-over is the statewalk model <c>backlog-rehost</c>.
/// </summary>
public sealed class BacklogHostMessageHandlerTests : IDisposable
{
    private const string Project = "origin:github.com/acme/app";
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-host");
    private readonly RecordingTransport _transport = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();
    private readonly Host _here, _there;
    private readonly string _to;
    private readonly BacklogHostAssigner _assigner;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));

    public BacklogHostMessageHandlerTests()
    {
        (_here, _there) = (new Host(_temp.Path), new Host(_temp.Path));
        var registry = new SessionTransportRegistry();
        var box = new WslTransportConfig { Distro = "box" };
        _to = box.ConnectionKey!;
        registry.Register("sm-1", box);
        var resolver = new SessionManagerBridgeResolver(new ProjectPlanMoveTests.StubManager(_here), new OneRemote(new ProjectPlanMoveTests.StubManager(_there)), registry);
        _assigner = new BacklogHostAssigner(() => _here, resolver, _time);
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        new BacklogHostMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_here), resolver).Register((t, h) => _routes[t] = h);
    }

    public void Dispose()
    {
        _assigner.Dispose();
        _temp.Dispose();
    }

    private Task RoundAsync() => _assigner.RoundAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    private async Task<string> AddAnywhereAsync(string prompt = "Fix the login") =>
        (await _here.SendRequestAsync("backlog.add", new { project = Project, prompt, unassignedHost = true, projectName = "app" })).Result!.Value
            .GetProperty("item").GetProperty("id").GetString()!;

    [Fact]
    public async Task AnItemWithoutAHost_GoesToTheLessBusyOne_ByItself()
    {
        (_here.Cpu, _there.Cpu) = (12, 2);
        await AddAnywhereAsync();
        await RoundAsync();
        Assert.Empty(_here.Items);
        var item = Assert.Single(_there.Items);
        Assert.False(item.UnassignedHost);
        Assert.Null(item.HeldAt);
        Assert.Null(item.Agent);
    }

    [Fact]
    public async Task AnItemWithoutAHost_IsTakenInPlace_WhenThisHostIsTheBest()
    {
        (_here.Cpu, _there.Cpu) = (2, 12);
        var id = await AddAnywhereAsync();
        await RoundAsync();
        Assert.Empty(_there.Items);
        var item = Assert.Single(_here.Items);
        Assert.Equal((id, false), (item.Id, item.UnassignedHost));
        Assert.Null(item.HeldAt);
    }

    [Fact]
    public async Task ItemsWithoutAHost_AreSpread_OneForEachHostARound()
    {
        for (var n = 0; n < 3; n++) await AddAnywhereAsync($"Task {n}");
        await RoundAsync();
        Assert.Single(_there.Items);
        Assert.Equal([false, true], _here.Items.Select(i => i.UnassignedHost).Order());
    }

    [Fact]
    public async Task WithoutAHostThatHasRoom_ItWaits()
    {
        await _here.SendRequestAsync("backlog.pause", new { });
        _there.Backlog.Service.ProjectRoot = _ => null;
        await AddAnywhereAsync();
        await RoundAsync();
        Assert.True(Assert.Single(_here.Items).UnassignedHost);
        Assert.Empty(_there.Items);
    }

    [Fact]
    public async Task AHostThatRefusedAnItem_IsAskedAgainOnlyLater_AndAnotherTakesIt()
    {
        (_here.Cpu, _there.Cpu) = (12, 2);
        _there.Refuse = "backlog.add";
        await AddAnywhereAsync();
        await RoundAsync();
        var item = Assert.Single(_here.Items);
        Assert.True(item.UnassignedHost);
        Assert.Null(item.HeldAt);
        await RoundAsync();
        Assert.False(Assert.Single(_here.Items).UnassignedHost);
        Assert.Single(_there.Asked, m => m == "backlog.add");
    }

    [Fact]
    public async Task OneTheUserHoldsBack_IsNotGivenAway()
    {
        var id = await AddAnywhereAsync();
        await _here.SendRequestAsync("backlog.hold", new { id, held = true });
        await RoundAsync();
        Assert.True(Assert.Single(_here.Items).UnassignedHost);
    }

    /// <summary>The user acts after the round has read the list, while it asks the hosts.</summary>
    [Theory]
    [InlineData("takes it here")]
    [InlineData("holds it back")]
    [InlineData("moves it")]
    public async Task WhatTheUserDoesDuringARound_Stands(string act)
    {
        (_here.Cpu, _there.Cpu) = (12, 2);
        var id = await AddAnywhereAsync();
        var service = _here.Backlog.Service;
        var done = false;
        _there.After = ("backlog.fit", () =>
        {
            if (done) return;
            done = true;
            Assert.Equal(BacklogService.Outcome.Done, (act switch
            {
                "takes it here" => service.TakeHere(id),
                "holds it back" => service.SetHeld(id, true),
                _ => service.HoldForMove(id, "the user's"),
            }).Outcome);
        });
        await RoundAsync();
        Assert.True(done);
        Assert.Empty(_there.Items);
        var item = Assert.Single(_here.Items);
        Assert.Equal((act != "takes it here", act != "takes it here", act == "moves it" ? "the user's" : null), (item.UnassignedHost, item.HeldAt is not null, item.Move?.By));
    }

    /// <summary>Those of a project whose host is away do not keep the others from being given one.</summary>
    [Fact]
    public async Task ManyItemsOfOneProject_DoNotHideAnotherProjects()
    {
        for (var n = 0; n < 12; n++) await AddAnywhereAsync($"Task {n}");
        const string other = "origin:github.com/acme/other";
        await _here.SendRequestAsync("backlog.add", new { project = other, prompt = "x", unassignedHost = true, projectName = "other" });
        var items = (await _here.SendRequestAsync("backlog.unassigned", new { })).Result!.Value.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("project").GetString()).ToList();
        Assert.Equal((10, 1), (items.Count(p => p == Project), items.Count(p => p == other)));
    }

    [Fact]
    public async Task AHostChosenByHand_CanBeTheOneItWaitsOn()
    {
        var id = await AddAnywhereAsync();
        var (type, said) = await RehostAsync(id, to: "local");
        Assert.Equal(("plan:rehost:result", id), (type, said.GetProperty("id").GetString()));
        Assert.False(Assert.Single(_here.Items).UnassignedHost);
    }

    /// <summary>The other host may have started it already.</summary>
    [Fact]
    public async Task OneThatIsMoving_IsNotTakenHere()
    {
        var id = await AddAnywhereAsync();
        var taken = BacklogService.Outcome.Done;
        _there.After = ("backlog.add", () => taken = _here.Backlog.Service.TakeHere(id).Outcome);
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Equal(BacklogService.Outcome.Moving, taken);
        Assert.Empty(_here.Items);
        Assert.Null(Assert.Single(_there.Items).HeldAt);
    }

    /// <summary>A session server from before this makes it Claude's, which nobody chose.</summary>
    [Fact]
    public async Task AHostThatCannotPickAnAgent_GivesItBack()
    {
        var id = await AddAnywhereAsync();
        _there.PicksClaude = true;
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "unsupported"), (type, said.GetProperty("code").GetString()));
        Assert.Empty(_there.Items);
        Assert.Null(Assert.Single(_here.Items).HeldAt);
    }

    [Fact]
    public async Task TheLessBusyHost_IsSuggested_AndEachSaysHowBusyItIs()
    {
        (_here.Cpu, _there.Cpu) = (12, 2);
        var (type, said) = await SendAsync("plan:fit", new { project = Project, agent = "claude", hostKey = "local" });
        Assert.Equal("plan:fit:result", type);
        Assert.Equal(_to, said.GetProperty("suggested").GetString());
        Assert.Equal("0 of 2 agents running, processor 75% busy, memory 25% full",
            said.GetProperty("hosts")[0].GetProperty("result").GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("no-project")]
    [InlineData("no-agent")]
    [InlineData("paused")]
    public async Task AHostThatCannotTakeIt_IsNotSuggested_AndSaysWhy(string why)
    {
        (_here.Cpu, _there.Cpu) = (12, 2);
        if (why == "no-project") _there.Backlog.Service.ProjectRoot = _ => null;
        if (why == "no-agent") _there.Backlog.HasAgent = _ => false;
        if (why == "paused") Assert.False((await _there.SendRequestAsync("backlog.pause", new { })).IsError);
        var (_, said) = await SendAsync("plan:fit", new { project = Project });
        Assert.Equal("local", said.GetProperty("suggested").GetString());
        Assert.Equal(why, said.GetProperty("hosts")[1].GetProperty("result").GetProperty("refusal").GetString());
    }

    [Fact]
    public async Task AnItem_GoesToTheOtherHost_WithWhatWasAsked()
    {
        var id = await _here.AddAsync("Fix the login", "high");
        var (type, said) = await RehostAsync(id);
        Assert.Equal("plan:rehost:result", type);
        Assert.Empty(_here.Items);
        var item = Assert.Single(_there.Items);
        Assert.Equal(said.GetProperty("id").GetString(), item.Id);
        Assert.Equal(("Fix the login", "high", "entered"), (item.Prompt, item.Priority, item.State));
        Assert.Null(item.HeldAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatItsAgentStartsOn_GoesAlong(bool asks)
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { Agent = "agy", Model = "gemini-helium-high", AsksPermissions = asks });
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        var item = Assert.Single(_there.Items);
        Assert.Equal(("agy", "gemini-helium-high", asks), (item.Agent, item.Model, item.AsksPermissions));
    }

    [Fact]
    public async Task ThatItIsToBePlannedAtOnceAndToldOf_GoesAlong()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { PlanAskedAt = _here.Time.GetUtcNow().UtcDateTime, NotifyOnPlan = true });
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        var item = Assert.Single(_there.Items);
        Assert.True(item is { NotifyOnPlan: true, IsPlanDue: true });
    }

    /// <summary>A session server from before models takes it without a word about the model.</summary>
    [Fact]
    public async Task AHostThatDoesNotKeepTheModel_GivesItBack()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { Model = "opus" });
        _there.Drops = "model";
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "unsupported"), (type, said.GetProperty("code").GetString()));
        Assert.Empty(_there.Items);
        var item = Assert.Single(_here.Items);
        Assert.Equal((null, "opus"), (item.HeldAt, item.Model));
    }

    /// <summary>A session server from before proof would ask its agent for none.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheProofChosenForIt_GoesAlong_OrTheItemStays(bool tooOld)
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { Proof = "video=never" });
        if (tooOld) _there.Drops = "proof";
        var (type, said) = await RehostAsync(id);
        Assert.Equal(tooOld ? "plan:rehost:error" : "plan:rehost:result", type);
        if (tooOld) Assert.Equal("unsupported", said.GetProperty("code").GetString());
        Assert.Empty((tooOld ? _there : _here).Items);
        Assert.Equal("video=never", Assert.Single((tooOld ? _here : _there).Items).Proof);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheBranchItsWorkStartsFrom_GoesAlong_OrTheItemStays(bool tooOld, bool saidOfTheProject)
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        if (saidOfTheProject) service.SetPlanSettings(null, Project, baseBranch: "develop");
        else service.Store.Put(service.Store.Get(id)! with { BaseBranch = "develop" });
        if (tooOld) _there.Drops = "baseBranch";
        var (type, said) = await RehostAsync(id);
        Assert.Equal(tooOld ? "plan:rehost:error" : "plan:rehost:result", type);
        if (tooOld) Assert.Equal("unsupported", said.GetProperty("code").GetString());
        Assert.Empty((tooOld ? _there : _here).Items);
        var item = Assert.Single((tooOld ? _here : _there).Items);
        Assert.Equal((null, tooOld && saidOfTheProject ? null : "develop"), (item.HeldAt, item.BaseBranch));
    }

    /// <summary>A window from before base branches does not say that it brings one.</summary>
    [Fact]
    public async Task AWindowThatWouldLoseTheBranch_CannotMoveTheItem()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { BaseBranch = "develop" });
        Assert.Equal(BacklogService.Outcome.HasBranch, service.HoldForMove(id, "m").Outcome);
        Assert.Null(service.Store.Get(id)!.HeldAt);
    }

    [Fact]
    public async Task OneThatWasHeldBack_IsHeldBackThereToo()
    {
        var id = await _here.AddAsync("Fix the login");
        await _here.SendRequestAsync("backlog.hold", new { id, held = true });
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.NotNull(Assert.Single(_there.Items).HeldAt);
    }

    [Fact]
    public async Task WhatTheOtherHostRefuses_StaysAsItWas()
    {
        var id = await _here.AddAsync("Fix the login");
        _there.Refuse = "backlog.add";
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "It stays on its host. No room."), (type, said.GetProperty("error").GetString()));
        Assert.Null(Assert.Single(_here.Items).HeldAt);
        Assert.Empty(_there.Items);
    }

    [Fact]
    public async Task OneAnAgentHeldBack_IsStillTheAgentsToLetGoOn_WhenItCannotMove()
    {
        var id = await _here.AddAsync("Fix the login");
        Assert.Equal(BacklogService.Outcome.Done, _here.Backlog.Service.SetHeld(id, true, byUser: false).Outcome);
        _there.Refuse = "backlog.add";
        Assert.Equal("plan:rehost:error", (await RehostAsync(id)).Type);
        var item = Assert.Single(_here.Items);
        Assert.NotNull(item.HeldAt);
        Assert.False(item.HeldByUser);
    }

    [Theory]
    [InlineData("backlog.fit", "unsupported")]
    [InlineData("no-project", "no-project")]
    public async Task AHostThatCannotTakeIt_IsNeverGivenIt(string why, string code)
    {
        var id = await _here.AddAsync("Fix the login");
        // An older one would not know "held back", and start its copy at once.
        if (why == "backlog.fit") _there.Unknown = why; else _there.Backlog.Service.ProjectRoot = _ => null;
        var (_, said) = await RehostAsync(id);
        Assert.Equal(code, said.GetProperty("code").GetString());
        Assert.StartsWith("It stays on its host. ", said.GetProperty("error").GetString());
        Assert.Null(Assert.Single(_here.Items).HeldAt);
        Assert.Empty(_there.Items);
        Assert.DoesNotContain("backlog.add", _there.Asked);
    }

    [Fact]
    public async Task WhatTheUserAnswered_GoesAlong()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { PlanAnswers = [new PlanReply("which?", "that one")] });
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Equal([new PlanReply("which?", "that one")], Assert.Single(_there.Items).PlanAnswers);
    }

    [Fact]
    public async Task AnItemWithWorkLeftInAFolder_StaysThere()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { Worktree = new BacklogWorktree(_temp.Path, "bl/x", "c", _temp.Path), WorktreeState = "kept: uncommitted changes" });
        var (_, said) = await RehostAsync(id);
        Assert.Equal("only-here", said.GetProperty("code").GetString());
        Assert.Empty(_there.Items);
    }

    /// <summary>Cut short after each step: still listed, and nothing that may start on both hosts.</summary>
    [Theory]
    [InlineData("backlog.add", true)]
    [InlineData("backlog.remove", false)]
    [InlineData("backlog.remove", true)]
    public async Task AHostThatGivesNoWord_LosesNothing_AndStartsNothingTwice(string method, bool done)
    {
        var id = await _here.AddAsync("Fix the login");
        var silent = method == "backlog.remove" ? _here : _there;
        (silent.Silent, silent.DoneAnyway) = (method, done);
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "no-word"), (type, said.GetProperty("code").GetString()));
        Assert.NotEmpty(_here.Items.Concat(_there.Items));
        Assert.All(_here.Items.Concat(_there.Items), i => Assert.NotNull(i.HeldAt));
    }

    [Fact]
    public async Task WhatWasTakenOutMeanwhile_LeavesNoCopy()
    {
        var id = await _here.AddAsync("Fix the login");
        _there.After = ("backlog.add", () => _here.Backlog.Service.Remove(id));
        Assert.Equal("plan:rehost:error", (await RehostAsync(id)).Type);
        Assert.Empty(_here.Items.Concat(_there.Items));
    }

    /// <summary>Its host could not write the removal down: it goes on there, or the user is told that it is held back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovalThatIsNotSaved_LeavesItGoingOnWhereItWas(bool stillFull)
    {
        var id = await _here.AddAsync("Fix the login");
        (_here.Refuse, _here.RefuseReason) = ("backlog.remove", "not-saved");
        if (stillFull) _there.After = ("backlog.add", () => _here.Unknown = "backlog.hold");
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "not-saved"), (type, said.GetProperty("code").GetString()));
        Assert.Equal("It stays on its host. Its host could not save the change." + (stillFull ? " It is held back there now: let it go on." : ""),
            said.GetProperty("error").GetString());
        Assert.Equal(stillFull, Assert.Single(_here.Items).HeldAt is not null);
        Assert.Empty(_there.Items);
    }

    /// <summary>It would have an agent on both hosts. One that was let go on is the user's choice, and may be the last there is.</summary>
    [Theory]
    [InlineData(BacklogStates.Running)]
    [InlineData(BacklogStates.Entered)]
    public async Task ARemovalThatIsNotSaved_LeavesItHeldBack_WhenTheCopyGoesOn(string copy)
    {
        var id = await _here.AddAsync("Fix the login");
        (_here.Refuse, _here.RefuseReason) = ("backlog.remove", "not-saved");
        _there.After = ("backlog.add", () => _there.Backlog.Service.Store.Put(Assert.Single(_there.Items) with { State = copy, HeldAt = null }));
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "It goes on at the other host, and it is still listed on its own host too: remove it there."),
            (type, said.GetProperty("error").GetString()));
        Assert.NotNull(Assert.Single(_here.Items).HeldAt);
        Assert.Equal(copy, Assert.Single(_there.Items).State);
    }

    /// <summary>What was told first is done first: one copy goes on, then the other is taken out. The first move must not take the last one.</summary>
    [Fact]
    public async Task AMoveThatLostIt_LeavesTheCopyTheUserLetGoOn()
    {
        var id = await _here.AddAsync("Fix the login");
        _there.After = ("backlog.add", () =>
        {
            _here.Backlog.Service.Remove(id);
            _there.Backlog.Service.SetHeld(Assert.Single(_there.Items).Id, false, byUser: true);
        });
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Empty(_here.Items);
        Assert.Null(Assert.Single(_there.Items).HeldAt);
    }

    /// <summary>The second one to hold it moves it; its hold is not taken for the user's.</summary>
    [Fact]
    public async Task TwoWindowsThatMoveIt_LeaveOneItem_ThatGoesOn()
    {
        var id = await _here.AddAsync("Fix the login");
        (string Type, JsonElement Payload) second = default;
        _there.AfterAsync = ("backlog.add", async () => second = await RehostAsync(id));
        var first = await RehostAsync(id);
        Assert.Equal("plan:rehost:result", second.Type);
        Assert.Equal("plan:rehost:error", first.Type);
        Assert.Empty(_here.Items);
        var item = Assert.Single(_there.Items);
        Assert.Equal(second.Payload.GetProperty("id").GetString(), item.Id);
        Assert.Null(item.HeldAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMoveAfterOneThatWasCutShort_KnowsHowItWasHeldBefore(bool usersHold)
    {
        var id = await _here.AddAsync("Fix the login");
        if (usersHold) await _here.SendRequestAsync("backlog.hold", new { id, held = true });
        _there.Silent = "backlog.add";
        Assert.Equal("plan:rehost:error", (await RehostAsync(id)).Type);
        Assert.NotNull(Assert.Single(_here.Items).HeldAt);
        _there.Silent = null;
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Empty(_here.Items);
        Assert.Equal(usersHold, Assert.Single(_there.Items).HeldAt is not null);
    }

    [Fact]
    public async Task OneThatIsLetGoOnMeanwhile_GoesOnWhereItIs_AndLeavesNoCopy()
    {
        var id = await _here.AddAsync("Fix the login");
        _there.AfterAsync = ("backlog.add", () => _here.SendRequestAsync("backlog.hold", new { id, held = false }));
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "It was not moved. Somebody changed it while it was being moved."), (type, said.GetProperty("error").GetString()));
        Assert.Null(Assert.Single(_here.Items).HeldAt);
        Assert.Empty(_there.Items);
    }

    /// <summary>The copy is of the old task: it goes, and the changed one goes on where it is.</summary>
    [Theory]
    [InlineData("prompt")]
    [InlineData("title")]
    [InlineData("priority")]
    [InlineData("order")]
    public async Task OneThatIsChangedMeanwhile_KeepsTheChange_AndStays(string what)
    {
        var id = await _here.AddAsync("Fix the login");
        await _here.AddAsync("Another");
        var service = _here.Backlog.Service;
        _there.After = ("backlog.add", () => Assert.Equal(BacklogService.Outcome.Done, what switch
        {
            "prompt" => service.Update(id, null, null, "Fix the logout").Outcome,
            "title" => service.Update(id, null, "Logout", null).Outcome,
            "priority" => service.Update(id, "urgent", null, null).Outcome,
            _ => service.Reorder(new(id, null, "top", "urgent")).Outcome,
        }));
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "It stays on its host. It was changed while it was being moved."), (type, said.GetProperty("error").GetString()));
        var item = service.Store.Get(id)!;
        Assert.True(item is { Prompt: "Fix the logout" } or { Title: "Logout" } or { Priority: "urgent" });
        Assert.Null(item.HeldAt);
        Assert.Null(item.Move);
        Assert.Empty(_there.Items);
        // The next one takes the task as it is now.
        _there.After = null;
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Equal((item.Prompt, item.Title, item.Priority), (Assert.Single(_there.Items).Prompt, _there.Items[0].Title, _there.Items[0].Priority));
    }

    [Fact]
    public async Task AnotherPlaceInLine_IsNoOtherTask()
    {
        var id = await _here.AddAsync("Fix the login");
        await _here.AddAsync("Another");
        _there.After = ("backlog.add", () => Assert.Equal(BacklogService.Outcome.Done, _here.Backlog.Service.Reorder(new(id, null, "bottom")).Outcome));
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
    }

    /// <summary>The hold for the move counts as the user's only while it is moved.</summary>
    [Fact]
    public async Task OneAnAgentHoldsBackMeanwhile_IsTheAgentsToLetGoOn()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        _there.After = ("backlog.add", () => service.SetHeld(id, true, byUser: false));
        Assert.Equal("plan:rehost:error", (await RehostAsync(id)).Type);
        Assert.NotNull(Assert.Single(_here.Items).HeldAt);
        Assert.Equal(BacklogService.Outcome.Done, service.SetHeld(id, false, byUser: false).Outcome);
    }

    [Fact]
    public async Task OneAnAgentHeldBack_ThatCannotBePutBack_IsSaidToBeHeld()
    {
        var id = await _here.AddAsync("Fix the login");
        _here.Backlog.Service.SetHeld(id, true, byUser: false);
        _there.Refuse = "backlog.add";
        _there.After = ("backlog.fit", () => _here.Silent = "backlog.hold");
        Assert.EndsWith("It is held back there now: let it go on.", (await RehostAsync(id)).Payload.GetProperty("error").GetString());
    }

    /// <summary>The user is not told to remove the only one that is left.</summary>
    [Fact]
    public async Task OneTakenOutMeanwhile_WhoseCopyGivesNoWord_IsNotSaidToBeOnBothHosts()
    {
        var id = await _here.AddAsync("Fix the login");
        _there.After = ("backlog.add", () => { _here.Backlog.Service.Remove(id); _there.Silent = "backlog.remove"; });
        Assert.Equal("It was taken out of the backlog of its host meanwhile. The other host may still have a copy, held back.",
            (await RehostAsync(id)).Payload.GetProperty("error").GetString());
    }

    /// <summary>"Start now" was for the plan the user saw.</summary>
    [Fact]
    public async Task OneWithAnotherPlanSince_IsNotStartedNow_WhenItCannotMove()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        service.Store.Put(service.Store.Get(id)! with { StartAskedAt = new DateTime(2026, 12, 24, 8, 0, 0, DateTimeKind.Utc) });
        _there.Refuse = "backlog.add";
        _there.After = ("backlog.fit", () => service.Store.Put(service.Store.Get(id)! with { PlanRevision = 7 }));
        Assert.Equal("plan:rehost:error", (await RehostAsync(id)).Type);
        Assert.Null(Assert.Single(_here.Items).StartAskedAt);
    }

    [Fact]
    public async Task OneThatWasToStartNow_StillIs_WhenItCannotMove()
    {
        var id = await _here.AddAsync("Fix the login");
        var service = _here.Backlog.Service;
        var asked = new DateTime(2026, 12, 24, 8, 0, 0, DateTimeKind.Utc);
        service.Store.Put(service.Store.Get(id)! with { StartAskedAt = asked });
        _there.Refuse = "backlog.add";
        Assert.Equal("plan:rehost:error", (await RehostAsync(id)).Type);
        Assert.Equal(asked, Assert.Single(_here.Items).StartAskedAt);
    }

    [Fact]
    public async Task OneAnAgentHeldBack_IsTheAgentsThereToo()
    {
        var id = await _here.AddAsync("Fix the login");
        _here.Backlog.Service.SetHeld(id, true, byUser: false);
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        var item = Assert.Single(_there.Items);
        Assert.NotNull(item.HeldAt);
        Assert.False(item.HeldByUser);
    }

    [Fact]
    public async Task AMove_IsNotAChoice_ForTheNextItemThere()
    {
        var id = await _here.AddAsync("Fix the login", "high");
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.NotEmpty(_here.Backlog.Choices.Projects);
        Assert.Empty(_there.Backlog.Choices.Projects);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneThatIsMoved_ButNotLetGoOnThere_IsMoved_AndSaysSo(bool refuses)
    {
        var id = await _here.AddAsync("Fix the login");
        if (refuses) _there.Refuse = "backlog.hold"; else _there.Silent = "backlog.hold";
        var (type, said) = await RehostAsync(id);
        Assert.Equal("plan:rehost:result", type);
        Assert.True(said.GetProperty("heldThere").GetBoolean());
        Assert.Empty(_here.Items);
        Assert.NotNull(Assert.Single(_there.Items).HeldAt);
    }

    [Fact]
    public async Task ACopyThatHasBegunBeforeItWasLetGoOn_IsMoved()
    {
        var id = await _here.AddAsync("Fix the login");
        _here.After = ("backlog.remove", () => _there.Backlog.Service.Store.Put(Assert.Single(_there.Items) with { State = BacklogStates.Running, HeldAt = null }));
        var (type, said) = await RehostAsync(id);
        Assert.Equal("plan:rehost:result", type);
        Assert.Equal(Assert.Single(_there.Items).Id, said.GetProperty("id").GetString());
        Assert.Empty(_here.Items);
    }

    [Fact]
    public async Task AnItemOfAFolderOfItsHost_StaysThere()
    {
        var added = await _here.SendRequestAsync("backlog.add", new { project = Project, prompt = "x", cwd = _temp.Path });
        var (_, said) = await RehostAsync(added.Result!.Value.GetProperty("item").GetProperty("id").GetString()!);
        Assert.Equal("only-here", said.GetProperty("code").GetString());
        Assert.Null(Assert.Single(_here.Items).HeldAt);
    }

    [Fact]
    public async Task AnItemThatSettlesTheBranchesOfItsHost_StaysThere()
    {
        var (_, item) = _here.Backlog.Service.SettleBranches(Project, "web");
        var (_, said) = await RehostAsync(item!.Id);
        Assert.Equal("only-here", said.GetProperty("code").GetString());
        Assert.Empty(_there.Items);
    }

    /// <summary>Its host was slow. By then the user may have acted on what they saw, so the move ends and the item goes on where it was.</summary>
    [Fact]
    public async Task AMoveThatTookTooLong_LeavesItGoingOnWhereItWas()
    {
        var id = await _here.AddAsync("Fix the login");
        _there.After = ("backlog.add", () => _here.Time.Advance(BacklogMove.Lasts));
        var (type, said) = await RehostAsync(id);
        Assert.Equal(("plan:rehost:error", "It stays on its host. The move took too long."), (type, said.GetProperty("error").GetString()));
        Assert.Null(Assert.Single(_here.Items).HeldAt);
        Assert.Empty(_there.Items);
    }

    /// <summary>Removed while the item can still be taken out on its host, the copy could be the last there was.</summary>
    [Fact]
    public async Task TheCopy_CanBeRemoved_OnlyOnceTheItemCannotGoAnyMore()
    {
        var id = await _here.AddAsync("Fix the login");
        var early = BacklogService.Outcome.Done;
        _there.After = ("backlog.add", () => early = _there.Backlog.Service.Remove(Assert.Single(_there.Items).Id));
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Equal(BacklogService.Outcome.Moving, early);
        var copy = Assert.Single(_there.Items).Id;
        _there.Time.Advance(BacklogArrival.Stays);
        Assert.Equal(BacklogService.Outcome.Done, _there.Backlog.Service.Remove(copy));
    }

    [Fact]
    public async Task OneThatHasJustCome_IsNotMovedOn_AndNotHeldForIt()
    {
        var id = await _here.AddAsync("Fix the login");
        var copy = (await RehostAsync(id)).Payload.GetProperty("id").GetString()!;
        var (type, said) = await RehostAsync(copy, _to, "local");
        Assert.Equal(("plan:rehost:error", "moving"), (type, said.GetProperty("code").GetString()));
        Assert.StartsWith("Nothing was changed. ", said.GetProperty("error").GetString());
        Assert.Null(Assert.Single(_there.Items).HeldAt);
        Assert.Empty(_here.Items);

        _there.Time.Advance(BacklogArrival.Stays);
        Assert.Equal("plan:rehost:result", (await RehostAsync(copy, _to, "local")).Type);
        Assert.Empty(_there.Items);
        Assert.Null(Assert.Single(_here.Items).HeldAt);
    }

    /// <summary>The window is gone, or a host is stuck: both say why they wait, and what was asked then changes nothing later.</summary>
    [Fact]
    public async Task OneCutShort_SaysOnBothHosts_ThatItMayBeOnTheOther_AndIsNotTakenOutLater()
    {
        var id = await _here.AddAsync("Fix the login");
        _here.Silent = "backlog.remove";
        Assert.Equal("no-word", (await RehostAsync(id)).Payload.GetProperty("code").GetString());
        _here.Silent = null;
        Assert.Contains("being moved to another host", await WhyAsync(_here));
        Assert.Contains("came from another host", await WhyAsync(_there));
        var (move, copy) = (Assert.Single(_here.Items).Move!.By, Assert.Single(_there.Items).Id);
        _here.Time.Advance(BacklogMove.Lasts);
        _there.Time.Advance(BacklogArrival.Stays);
        Assert.Equal(BacklogService.Outcome.Late, _here.Backlog.Service.Remove(id, move: move));
        Assert.Equal(BacklogService.Outcome.Late, _there.Backlog.Service.Remove(copy, ifHeld: true, move: move));
        // The user holds it now, and no move does.
        Assert.Equal(BacklogService.Outcome.Done, _there.Backlog.Service.SetHeld(copy, false).Outcome);
        _there.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(BacklogService.Outcome.Done, _there.Backlog.Service.SetHeld(copy, true).Outcome);
        Assert.StartsWith("You put it back", await WhyAsync(_there));
    }

    /// <summary>The other host does not know the item it waits for, and nothing would ever free the one that waits for it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneThatWaitsForAnother_OrIsWaitedFor_StaysWithIt(bool theOneThatWaits)
    {
        var (needed, waits) = (await _here.AddAsync("First"), await _here.AddAsync("Then"));
        LetWait(waits, needed);
        var (type, said) = await RehostAsync(theOneThatWaits ? waits : needed);
        Assert.Equal(("plan:rehost:error", "linked"), (type, said.GetProperty("code").GetString()));
        Assert.All(_here.Items, i => Assert.Null(i.HeldAt));
        Assert.Empty(_there.Items);
    }

    [Fact]
    public async Task OneThatIsWaitedForMeanwhile_Stays()
    {
        var (id, other) = (await _here.AddAsync("First"), await _here.AddAsync("Then"));
        _there.After = ("backlog.add", () => LetWait(other, id));
        Assert.Equal("linked", (await RehostAsync(id)).Payload.GetProperty("code").GetString());
        Assert.All(_here.Items, i => Assert.Null(i.HeldAt));
        Assert.Empty(_there.Items);
    }

    private const int BigBytes = 2_500_000; // more than two slices

    private async Task<string> AddWithFilesAsync()
    {
        var bytes = new byte[BigBytes];
        new Random(1).NextBytes(bytes);
        var files = new[] { _here.Upload("big.bin", bytes), _here.Upload("empty.txt", []) }.Select(uploadId => new { uploadId });
        return (await _here.SendRequestAsync("backlog.add", new { project = Project, prompt = "Look", files })).Result!.Value.GetProperty("item").GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task AttachedFiles_GoWithTheItem()
    {
        var id = await AddWithFilesAsync();
        var before = Assert.Single(_here.Items).Files!;
        var bytes = File.ReadAllBytes(before[0].Path);
        var (type, payload) = await RehostAsync(id);
        Assert.True(type == "plan:rehost:result", payload.GetRawText());
        Assert.Empty(_here.Items);
        var after = Assert.Single(_there.Items).Files!;
        Assert.Equal(["big.bin", "empty.txt"], after.Select(f => f.Name));
        Assert.Equal(bytes, File.ReadAllBytes(after[0].Path));
        Assert.All(before, f => Assert.False(File.Exists(f.Path)));
        Assert.Empty(_there.LeftUploads);
    }

    [Fact]
    public async Task AttachedFiles_AreNotLeftBehind_ForAHostThatTakesNone()
    {
        var id = await AddWithFilesAsync();
        _there.Backlog.Uploads = null;
        var (_, payload) = await RehostAsync(id);
        Assert.Equal("unsupported", payload.GetProperty("code").GetString());
        Assert.DoesNotContain("paste.fileBegin", _there.Asked);
        Assert.Null(Assert.Single(_here.Items).HeldAt);
        Assert.Empty(_there.Items);
    }

    [Fact]
    public async Task AttachedFilesThatDoNotGetThere_ChangeNothing()
    {
        var id = await AddWithFilesAsync();
        File.Delete(Assert.Single(_here.Items).Files![0].Path);
        var (_, payload) = await RehostAsync(id);
        Assert.Equal("files", payload.GetProperty("code").GetString());
        Assert.StartsWith("Nothing was changed.", payload.GetProperty("error").GetString());
        Assert.Null(Assert.Single(_here.Items).HeldAt);
        Assert.Empty(_there.Items);
        Assert.Empty(_there.LeftUploads);
    }

    [Fact]
    public async Task AnItemThatCanOnlyRunHere_HasNoFilesCopied()
    {
        var id = await AddWithFilesAsync();
        var store = _here.Backlog.Service.Store;
        store.Put(store.Get(id)! with { Cwd = "/w/app" });
        Assert.Equal("only-here", (await RehostAsync(id)).Payload.GetProperty("code").GetString());
        Assert.DoesNotContain("paste.fileBegin", _there.Asked);
        Assert.Null(Assert.Single(_here.Items).HeldAt);
    }

    [Fact]
    public async Task ARefusedMove_LeavesNoUploads()
    {
        var id = await AddWithFilesAsync();
        _there.Refuse = "backlog.add";
        await RehostAsync(id);
        var item = Assert.Single(_here.Items);
        Assert.Null(item.HeldAt);
        Assert.All(item.Files!, f => Assert.True(File.Exists(f.Path)));
        Assert.Empty(_there.LeftUploads);
    }

    [Fact]
    public async Task AHostFromBeforeFiles_StillGivesItsItemsAway()
    {
        var id = await _here.AddAsync("Fix the login");
        _here.Unknown = "backlog.files";
        Assert.Equal("plan:rehost:result", (await RehostAsync(id)).Type);
        Assert.Single(_there.Items);
    }

    /// <summary>A daemon says why it refuses. Anything else may have come after the step was done.</summary>
    [Fact]
    public async Task AnErrorThatNamesNoReason_IsNoRefusal()
    {
        var id = await _here.AddAsync("Fix the login");
        (_there.Refuse, _there.RefuseReason) = ("backlog.add", null);
        Assert.Equal("no-word", (await RehostAsync(id)).Payload.GetProperty("code").GetString());
        Assert.NotNull(Assert.Single(_here.Items).HeldAt);
    }

    private void LetWait(string id, string needed)
    {
        var at = _here.Time.GetUtcNow().UtcDateTime;
        var (_, _, problem) = _here.Backlog.Service.SetPlan(id, new WorkPlan
        {
            Summary = "x", Touches = ["src/one"], CheckedCommit = new string('a', 40), CheckedAt = at, Revision = 0, WrittenBy = "agent", WrittenAt = at, DependsOn = [needed],
        }, 0);
        Assert.Null(problem);
    }

    private static async Task<string> WhyAsync(Host host) => (await host.SendRequestAsync("backlog.list", new { })).Result!.Value
        .GetProperty("items")[0].GetProperty("planning").GetProperty("why").GetProperty("text").GetString()!;

    private Task<(string Type, JsonElement Payload)> RehostAsync(string id, string from = "local", string? to = null) => SendAsync("plan:rehost", new { hostKey = from, id, to = to ?? _to });

    private async Task<(string Type, JsonElement Payload)> SendAsync(string type, object payload)
    {
        await _routes[type](JsonSerializer.SerializeToElement(payload)).WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(_transport.Snapshot()[^1]);
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    /// <summary>A host's real backlog behind a bridge that can refuse a method, or give no word after it.</summary>
    private sealed class Host : ISessionBridge
    {
        public readonly BacklogRpcHandler Backlog;
        public double Cpu = 1;
        public string? Refuse, Silent, Unknown, Drops;
        public string? RefuseReason = "too-many";
        public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
        public readonly List<string> Asked = [];
        public bool DoneAnyway;
        /// <summary>As a session server that knows no item without an agent.</summary>
        public bool PicksClaude;
        public (string Method, Action Act)? After;
        public (string Method, Func<Task> Act)? AfterAsync;

        private readonly PasteRpcHandler _paste;
        private readonly FileRpcHandler _files = new();
        private readonly string _own;

        /// <summary>What was uploaded and is no item's.</summary>
        public string[] LeftUploads => Directory.Exists(Path.Combine(_own, "pasted-files"))
            ? [.. Directory.EnumerateFiles(Path.Combine(_own, "pasted-files"), "*", SearchOption.AllDirectories)] : [];

        public string Upload(string name, byte[] bytes)
        {
            var id = _paste.Begin(name, bytes.Length, BacklogFiles.UploadKey, null)!;
            for (var at = 0; at < bytes.Length; at += PasteRpcHandler.MaxChunkBytes)
                PasteUploads.Append(_paste, id, at, bytes.AsSpan(at, Math.Min(PasteRpcHandler.MaxChunkBytes, bytes.Length - at)).ToArray());
            PasteUploads.End(_paste, id);
            return id;
        }

        public Host(string dir)
        {
            _own = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            _paste = new PasteRpcHandler(Path.Combine(_own, "pasted-images"), Time);
            var projects = new ProjectRegistry(null, Time, home: Path.Combine(dir, "home"));
            projects.Record("/w/app", new RepoIdentity(RepoIdentityStates.Repo, "/w/app", "/w/app", "main", false, "github.com/acme/app"), opened: false);
            var service = new BacklogService(new BacklogStore(null), Time, maxRunning: 2, plansFirst: true) { NudgeOnChange = false, ProjectRoot = _ => dir, Files = new BacklogFiles(Path.Combine(_own, "backlog-files"), Time) };
            Backlog = new BacklogRpcHandler(service, projects)
            {
                HasAgent = _ => true,
                Uploads = _paste,
                Measure = _ => Task.FromResult(new HostResourcesResponse("h", "linux", null, 16, 32_000, Cpu, 8_000, 0, [], null)),
            };
        }

        public IReadOnlyList<BacklogItem> Items => Backlog.Service.List().ToList();

        public async Task<string> AddAsync(string prompt, string priority = "normal") =>
            (await SendRequestAsync("backlog.add", new { project = Project, prompt, priority })).Result!.Value.GetProperty("item").GetProperty("id").GetString()!;

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Asked.Add(method);
            if (method == Unknown) return new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found", null));
            if (method == Refuse) return new JsonRpcResponse(1L, null, new JsonRpcError(-32602, "No room", JsonSerializer.SerializeToElement(new { reason = RefuseReason })));
            if (method == Silent && !DoneAnyway) throw new IOException("gone");
            var asked = JsonSerializer.SerializeToNode(@params);
            if (Drops is { } unknown) (asked as System.Text.Json.Nodes.JsonObject)?.Remove(unknown);
            if (PicksClaude && method == "backlog.add") asked!["agent"] = "claude";
            Func<string, ServerClient, JsonRpcRequest, CancellationToken, Task> daemon =
                method.StartsWith("paste.", StringComparison.Ordinal) ? _paste.HandleAsync : method.StartsWith("file.", StringComparison.Ordinal) ? _files.HandleAsync : Backlog.HandleAsync;
            var answer = await ProjectPlanMoveTests.DaemonBridge.CallAsync(daemon, method, asked?.ToJsonString() ?? "null", ct);
            if (method == After?.Method) After.Value.Act();
            if (AfterAsync is { } next && method == next.Method) { AfterAsync = null; await next.Act(); }
            return method == Silent ? throw new IOException("gone") : answer;
        }

        string ISessionBridge.Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class OneRemote(ISessionBridgeManager manager) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => config is WslTransportConfig ? manager : null;
        public bool IsRemoteDaemon(TransportConfig? config) => config is WslTransportConfig;
        public bool TriggerReconnect(string connectionKey) => false;
        public bool CancelConnect(string connectionKey) => false;
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _sent = new();
        public string[] Snapshot() => _sent.ToArray();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _sent.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
