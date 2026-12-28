using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The user's goals go from host to host (<see cref="GoalCarrier"/>), over the session server's own goal store and methods. The model is
/// tests/Statewalk/models/checked/goal-carrier.kdl.
/// </summary>
public sealed class GoalCarrierTests : IDisposable
{
    private const string Shared = "origin:github.com/acme/orchard";
    private readonly TestTempDir _temp = TestTempDir.Create("goal-carrier");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 24, 11, 30, 0, TimeSpan.Zero));
    private readonly GoalHost _here, _cellar, _attic;
    private readonly GoalCarrier _carrier;
    private int _told;

    public GoalCarrierTests()
    {
        _here = Host("local");
        _cellar = Host("workspace://me@cellar:22");
        _attic = Host("workspace://me@attic:22");
        _carrier = new GoalCarrier(() => Interlocked.Increment(ref _told), _time);
    }

    public void Dispose()
    {
        _carrier.Dispose();
        _temp.Dispose();
    }

    private GoalHost Host(string uri) => new(_temp.Path, uri, _time);

    private GoalHost.Bridge Connect(GoalHost host, Action<GoalHost.Bridge>? with = null)
    {
        var bridge = host.Connect();
        with?.Invoke(bridge);
        _carrier.Connected(host.Config, bridge);
        return bridge;
    }

    private static Task Until(Func<bool> holds, string what) => EventWaiters.WaitForConditionAsync(holds, TestTimeouts.Hang, what);
    /// <summary>
    /// Waits while time passes. What is on its way when the test moves the time runs late, and is tried again after a pause, which ends
    /// only if the time goes on.
    /// </summary>
    private Task UntilInTime(Func<bool> holds, string what) => EventWaiters.WaitForConditionAsync(() =>
    {
        if (holds()) return true;
        _time.Advance(GoalCarrier.FirstPause);
        return false;
    }, TestTimeouts.Hang, what, TimeSpan.FromMilliseconds(100));
    private static Task Alike(params GoalHost[] hosts) => Until(() => hosts.Select(h => h.All()).Distinct().Count() == 1, "all hosts to hold the same goals");
    private static string[] Titles(GoalHost host) => [.. host.Goals.Read().Goals.Values.Where(g => !g.Deleted).Select(g => g.Title).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AChange_GoesToEveryOtherConnectedHost()
    {
        Connect(_here);
        Connect(_cellar);
        Connect(_attic);
        var made = _here.Goals.Create("Autumn harvest", "2027-01-15");
        _carrier.Changed(_here, made);
        _carrier.Changed(_here, _here.Goals.Link(made.Goals[0].Id, Shared, "branch:pears"));

        await Until(() => _attic.Goals.Read().Links.Count == 1 && _cellar.Goals.Read().Links.Count == 1, "the piece's goal");
        await Alike(_here, _cellar, _attic);
        Assert.Equal("2027-01-15", Assert.Single(_attic.Goals.Read().Goals.Values).DueOn);
        Assert.Empty(_carrier.Behind());
    }

    [Fact]
    public async Task AHostThatIsAway_IsNamed_AndGetsTheChangeWhenItIsBack()
    {
        Connect(_here);
        var cellar = Connect(_cellar);
        await Until(() => cellar.Count("goal.records") > 0, "the comparison");
        cellar.Drop();
        _carrier.Changed(_here, _here.Goals.Create("Autumn harvest", null));

        var behind = Assert.Single(_carrier.Behind());
        Assert.Equal((_cellar.Key, "cellar", false), (behind.HostKey, behind.Label, behind.Connected));

        Connect(_cellar);
        await Alike(_here, _cellar);
        await Until(() => _carrier.Behind().Count == 0, "nobody to be behind");
        Assert.Equal(["Autumn harvest"], Titles(_cellar));
    }

    [Fact]
    public async Task HostsWithGoalsOfTheirOwn_AllGetAll_InWhateverOrderTheyConnect()
    {
        _here.Goals.Create("Here", null);
        _cellar.Goals.Create("Cellar", null);
        var gone = _attic.Goals.Create("Attic", null).Goals[0];
        _attic.Goals.Delete(gone.Id, gone.Revision);

        Connect(_attic);
        Connect(_cellar);
        Connect(_here);
        await Until(() => Titles(_attic).Length == 2 && Titles(_cellar).Length == 2 && Titles(_here).Length == 2, "both goals everywhere");
        await Alike(_here, _cellar, _attic);
        // The deletion went too, or the goal would come back from a host that still had it.
        Assert.Contains(_here.Goals.Read().Goals.Values, g => g.Id == gone.Id && g.Deleted);
    }

    /// <summary>Made after a host was read and before the comparison is done: neither reading shows it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeDuringTheComparison_IsNotLost(bool madeWhereItWasReadLast)
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var here = Connect(_here);
        _here.Goals.Create("Before", null);
        // The host that connects is read first, the other one after it: once that has answered, both were read.
        here.OnDone = method =>
        {
            if (method != "goal.records") return Task.CompletedTask;
            read.TrySetResult();
            return goOn.Task;
        };
        Connect(_cellar);
        await read.Task.WaitAsync(TestTimeouts.Hang);

        var on = madeWhereItWasReadLast ? _here : _cellar;
        _carrier.Changed(on, on.Goals.Create("Meanwhile", null));
        goOn.SetResult();

        await Until(() => Titles(_here).Length == 2 && Titles(_cellar).Length == 2, "both goals on both hosts");
        await Alike(_here, _cellar);
    }

    [Fact]
    public async Task AHostThatGoesWhileItIsWrittenTo_GetsItWhenItIsBack()
    {
        Connect(_here);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cellar = Connect(_cellar, b => b.OnAsked = method =>
        {
            if (method != "goal.merge") return Task.CompletedTask;
            asked.TrySetResult();
            return Task.Delay(Timeout.Infinite);
        });
        _carrier.Changed(_here, _here.Goals.Create("Autumn harvest", null));
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        cellar.Drop();
        Assert.Equal(_cellar.Key, Assert.Single(_carrier.Behind()).HostKey);
        Assert.Empty(Titles(_cellar));

        Connect(_cellar);
        await Alike(_here, _cellar);
        await Until(() => _carrier.Behind().Count == 0, "nobody to be behind");
    }

    [Fact]
    public async Task AnOlderHost_IsAskedOnce_AndSaidNothingOf()
    {
        Connect(_here);
        var older = Connect(_cellar, b => b.IsOlder = true);
        await Until(() => older.Asked.Length == 1, "the one question");
        // One comparison at a time: when the next host is read, the older one's refusal has arrived. Were the time moved before that, the
        // question would run late and rightly be asked again.
        var attic = Connect(_attic);
        await Until(() => attic.Count("goal.records") > 0, "the next comparison");
        for (var i = 0; i < 3; i++)
        {
            _carrier.Changed(_here, _here.Goals.Create("Goal " + i, null));
            _time.Advance(GoalCarrier.LongestPause);
        }
        await UntilInTime(() => Titles(_attic).Length == 3 && _carrier.Behind().Count == 0, "the goals on the other host");
        older.Drop();
        _carrier.Changed(_here, _here.Goals.Create("One more", null));
        Assert.Empty(_carrier.Behind());
        Assert.Single(older.Asked);
    }

    /// <summary>It waits for its own comparison while another host's comparison turns to it and is refused.</summary>
    [Fact]
    public async Task AnOlderHostThatAnotherOneAsked_IsNotAskedAgainByItsOwnComparison()
    {
        var here = Connect(_here);
        var cellar = Connect(_cellar);
        await Until(() => cellar.Count("goal.records") > 0, "the comparison");
        _carrier.Changed(_here, _here.Goals.Create("Autumn harvest", null));
        await Until(() => Titles(_cellar).Length == 1, "both to be level");

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        here.OnAsked = _ =>
        {
            asked.TrySetResult();
            return goOn.Task;
        };
        // This computer is compared with the cellar, which goes meanwhile: the next it turns to is the older host.
        _carrier.Unsure(_here.Key);
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        var older = Connect(_attic, b => b.IsOlder = true);
        cellar.Drop();
        goOn.SetResult();
        await Until(() => older.Asked.Length > 0, "the older host to be asked");

        // Compared after the older one had its turn.
        var back = Connect(_cellar);
        await Until(() => back.Count("goal.records") > 0, "the comparison after it");
        Assert.Single(older.Asked);
    }

    [Fact]
    public async Task WhatFails_IsTriedAgainAfterAPause_AndNotBefore()
    {
        Connect(_here);
        var fails = true;
        var cellar = Connect(_cellar, b => b.OnAsked = method => method == "goal.merge" && Volatile.Read(ref fails) ? Task.FromException(new IOException("no")) : Task.CompletedTask);
        _carrier.Changed(_here, _here.Goals.Create("Autumn harvest", null));
        await Until(() => _carrier.Behind().Count == 1, "the host to be behind");
        Assert.True(Assert.Single(_carrier.Behind()).Connected);
        Assert.Equal(1, cellar.Count("goal.merge"));

        // More work for it starts no attempt of its own.
        _carrier.Changed(_here, _here.Goals.Create("Winter pruning", null));
        _time.Advance(GoalCarrier.FirstPause - TimeSpan.FromSeconds(1));
        Assert.Equal(1, cellar.Count("goal.merge"));

        Volatile.Write(ref fails, false);
        // The worker sets its timer by itself: go on until it has seen the time pass.
        await Until(() =>
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            return Titles(_cellar).Length == 2;
        }, "the next attempt");
        await Until(() => _carrier.Behind().Count == 0, "nobody to be behind");
        Assert.Equal(2, cellar.Count("goal.merge"));
    }

    [Fact]
    public async Task AHostThatCannotBeRead_KeepsNoOtherFromBeingCompared()
    {
        Connect(_here);
        Connect(_cellar);
        _cellar.Goals.Create("Cellar", null);
        _carrier.Unsure(_cellar.Key);
        await Alike(_here, _cellar);

        // From now on this computer does not answer.
        _carrier.Dispose();
        using var carrier = new GoalCarrier(() => { }, _time);
        var here = _here.Connect();
        carrier.Connected(_here.Config, here);
        carrier.Connected(_cellar.Config, _cellar.Connect());
        await Until(() => here.Count("goal.records") > 0, "the first two to be compared");
        here.OnAsked = _ => Task.FromException(new IOException("no"));
        carrier.Connected(_attic.Config, _attic.Connect());
        await Alike(_cellar, _attic);
    }

    /// <summary>A project that is a folder on one host is not the same one elsewhere. The refusal is an answer: nothing is asked again.</summary>
    [Fact]
    public async Task ALinkThatOnlyMeansSomethingOnItsHost_StaysThere_AndIsNoFailure()
    {
        Connect(_here);
        var cellar = Connect(_cellar);
        var goal = _here.Goals.Create("Autumn harvest", null);
        _carrier.Changed(_here, goal);
        _carrier.Changed(_here, _here.Goals.Link(goal.Goals[0].Id, "repo:/w/orchard", "branch:pears"));
        await Until(() => cellar.Asked.Any(a => a.Method == "goal.merge" && a.Params.GetProperty("links").GetArrayLength() == 1), "the link to be offered");
        await Until(() => Titles(_cellar).Length == 1, "the goal");
        var asked = cellar.Count("goal.merge");
        for (var i = 0; i < 3; i++) _time.Advance(GoalCarrier.LongestPause);
        Assert.Empty(_carrier.Behind());
        Assert.Empty(_cellar.Goals.Read().Links);
        Assert.Equal(asked, cellar.Count("goal.merge"));
    }

    [Fact]
    public async Task AHostThatGaveNoWord_IsComparedAgain_SoWhatItMadeIsFound()
    {
        Connect(_here);
        var cellar = Connect(_cellar);
        await Until(() => cellar.Count("goal.records") > 0, "the comparison");
        _cellar.Goals.Create("Made without a word", null);
        _carrier.Unsure(_cellar.Key);
        await Until(() => Titles(_here).Length == 1, "the goal here");
        await Alike(_here, _cellar);
    }

    /// <summary>Made without a word after both hosts were read: this comparison has not seen it, so it must not end the doubt.</summary>
    [Fact]
    public async Task AHostThatGaveNoWordDuringAComparison_IsComparedOnceMore()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var here = Connect(_here);
        here.OnDone = method =>
        {
            if (method != "goal.records") return Task.CompletedTask;
            read.TrySetResult();
            return goOn.Task;
        };
        Connect(_cellar);
        await read.Task.WaitAsync(TestTimeouts.Hang);

        _here.Goals.Create("Made without a word", null);
        _carrier.Unsure(_here.Key);
        goOn.SetResult();

        await Until(() => Titles(_cellar).Length == 1, "the goal on the other host");
        await Alike(_here, _cellar);
    }

    /// <summary>The window gave up on a change that still waits for git on its host, and is written after the window asks again.</summary>
    [Fact]
    public async Task AChangeWrittenAfterTheWindowGaveUpOnIt_IsWaitedFor_BeforeItsHostIsRead()
    {
        var here = Connect(_here);
        var cellar = Connect(_cellar);
        // Of both: the first comparison reads one host after the other, in either order, and each only once.
        await Until(() => here.Count("goal.records") > 0 && cellar.Count("goal.records") > 0, "the first comparison to have read both");
        var reads = here.Count("goal.records");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // As the session server does: a merge waits for the changes that were asked before it, a reading does not.
        here.OnAsked = method =>
        {
            if (method != "goal.merge") return Task.CompletedTask;
            asked.TrySetResult();
            return written.Task;
        };
        _carrier.Unsure(_here.Key);
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(reads, here.Count("goal.records"));

        _here.Goals.Create("Written late", null);
        written.SetResult();
        await Until(() => Titles(_cellar).Length == 1, "the goal on the other host");
    }

    [Fact]
    public async Task ADoubtAboutAHostThatIsAway_IsSettledWhenItIsBack()
    {
        Connect(_here);
        var before = Connect(_cellar);
        await Until(() => before.Count("goal.records") > 0, "the comparison");
        before.Drop();
        _carrier.Unsure(_cellar.Key);
        var asked = new ConcurrentQueue<string>();
        var after = Connect(_cellar, b => b.OnAsked = method => { asked.Enqueue(method); return Task.CompletedTask; });
        await Until(() => after.Count("goal.records") > 0, "the comparison after it is back");
        Assert.Equal("goal.merge", asked.First());
    }

    [Fact]
    public void ALinkThatOnlyMeansSomethingOnItsHost_LeavesNoHostBehind()
    {
        Connect(_here);
        // Gone before there was anything to bring it.
        Connect(_cellar).Drop();
        var goal = _here.Goals.Create("Autumn harvest", null).Goals[0];
        _carrier.Changed(_here, _here.Goals.Link(goal.Id, "repo:/w/orchard", "branch:pears") with { Goals = [] });
        Assert.Empty(_carrier.Behind());
        _carrier.Changed(_here, _here.Goals.Link(goal.Id, Shared, "branch:pears") with { Goals = [] });
        Assert.Equal(_cellar.Key, Assert.Single(_carrier.Behind()).HostKey);
    }

    [Fact]
    public async Task ACopyThatDoesNotHold_IsAnsweredWithTheOneThatDoes_AndThatGoesToTheOthers()
    {
        Connect(_here);
        Connect(_cellar);
        Connect(_attic);
        var goal = _here.Goals.Create("Autumn harvest", null).Goals[0];
        _carrier.Changed(_here, new([goal], []));
        await Alike(_here, _cellar, _attic);
        await Until(() => Titles(_attic).Length == 1, "the goal everywhere");

        // Changed twice in the cellar without this window's knowledge, and once here.
        _time.Advance(TimeSpan.FromSeconds(1));
        var later = _cellar.Goals.Edit(goal.Id, 1, g => g with { Title = "Autumn harvest, pears" }).Goals[0];
        _cellar.Goals.Edit(goal.Id, later.Revision, g => g with { DueOn = "2027-01-15" });
        _carrier.Changed(_here, _here.Goals.Edit(goal.Id, 1, g => g with { Title = "Harvest" }));

        await Until(() => Titles(_here)[0] == "Autumn harvest, pears", "the copy that holds, here");
        await Alike(_here, _cellar, _attic);
    }

    [Fact]
    public async Task ManyRecords_GoTwoHundredACall_WithOneCallAtATime()
    {
        Connect(_here);
        var goal = _here.Goals.Create("Autumn harvest", null).Goals[0];
        for (var i = 0; i < 449; i++) _here.Goals.Link(goal.Id, Shared, "branch:row-" + i);
        var (running, most) = (0, 0);
        var cellar = Connect(_cellar, b =>
        {
            b.OnAsked = _ => { most = Math.Max(most, Interlocked.Increment(ref running)); return Task.CompletedTask; };
            b.OnDone = _ => { Interlocked.Decrement(ref running); return Task.CompletedTask; };
        });
        await Alike(_here, _cellar);
        var calls = cellar.Asked.Where(a => a.Method == "goal.merge").Select(a => a.Params.GetProperty("goals").GetArrayLength() + a.Params.GetProperty("links").GetArrayLength()).ToArray();
        Assert.Equal([200, 200, 50], calls);
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task AfterItsEnd_NothingIsAskedAnyMore()
    {
        Connect(_here);
        var cellar = Connect(_cellar);
        await Until(() => cellar.Count("goal.records") > 0, "the comparison");
        _carrier.Dispose();
        var asked = cellar.Asked.Length;
        _carrier.Changed(_here, _here.Goals.Create("Autumn harvest", null));
        var late = _attic.Connect();
        _carrier.Connected(_attic.Config, late);
        _time.Advance(GoalCarrier.LongestPause);
        Assert.Equal(asked, cellar.Asked.Length);
        Assert.Empty(late.Asked);
    }

    /// <summary>A newer session server's field is not this build's to drop.</summary>
    [Fact]
    public async Task ARecord_GoesOnWhole()
    {
        Connect(_here);
        var cellar = Connect(_cellar);
        const string goal = """{"id":"g1","title":"Autumn harvest","state":"open","revision":1,"changedAt":1,"createdAt":1,"version":"v1","colour":{"of":"pears"}}""";
        _carrier.Changed(_here.Key, [JsonDocument.Parse(goal).RootElement], []);
        await Until(() => cellar.Count("goal.merge") == 1, "the merge");
        var sent = cellar.Asked.Single(a => a.Method == "goal.merge").Params;
        Assert.Equal(goal, Assert.Single(sent.GetProperty("goals").EnumerateArray()).GetRawText());
        Assert.True(sent.GetProperty("window").GetBoolean());
        Assert.False(sent.TryGetProperty("remote", out _));
    }
}
