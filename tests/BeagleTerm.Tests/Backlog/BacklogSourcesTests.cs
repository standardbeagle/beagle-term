using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The adapter contract as the core drives it (docs/design/backlog/DESIGN.md §8), against a fake source that keeps its
/// own tasks and leases: a pull imports each ready item once and claims nothing; the claim comes just before the start;
/// someone else's claim skips the item quietly; an unreachable source makes it wait uncounted; a run's end completes or
/// releases its work; the lease is renewed while it runs; pause, removal and dismissal hold for imported items too.
/// Ticks, pulls and renewals are driven by hand, so nothing here depends on timing.
/// </summary>
public sealed class BacklogSourcesTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("backlog-src");
    private string _root => _rootTemp.Path;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly HashSet<string> _live = [];
    /// <summary>The prompt each started item's terminal was given, by item id.</summary>
    private readonly Dictionary<string, string> _startedWith = [];
    private readonly FakeSource _fake = new();

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    /// <summary>
    /// A stand-in for an external tracker: tasks that are ready unless someone holds them, leases by holder, and every
    /// call recorded. <see cref="Reachable"/> false makes every call throw as a source that is down does.
    /// </summary>
    private sealed class FakeSource : IBacklogSource
    {
        public readonly List<(string Ref, string Title, string Priority)> Ready = [];
        /// <summary>Ref → holder of its lease.</summary>
        public readonly Dictionary<string, string> Leases = [];
        public readonly List<string> Calls = [];
        public readonly List<(string Ref, string Why)> Released = [];
        public readonly List<string> Completed = [];
        public bool Reachable = true;
        public bool CompletePull = true;
        public SourceRenewal? NextRenewal;
        /// <summary>The next claim's answer; the lease the item had when it was last claimed.</summary>
        public SourceClaim? NextClaim;
        public BacklogLease? LastLease;
        /// <summary>A renewal waits for this before it is done.</summary>
        public Task RenewalDone = Task.CompletedTask;
        /// <summary>A release waits for this before it is done.</summary>
        public Task Releasing = Task.CompletedTask;
        /// <summary>A release was asked for.</summary>
        public readonly TaskCompletionSource ReleaseAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>A claim is granted, and its answer waits for this.</summary>
        public Task ClaimAnswered = Task.CompletedTask;
        /// <summary>What happens on the host while a renewal is under way.</summary>
        public Action? Renewing;
        public readonly Dictionary<string, string[]> Tags = [];
        /// <summary>A pull's answer is made, and waits for this.</summary>
        public Task PullAnswered = Task.CompletedTask;

        /// <summary>Somebody changes the task in the tracker.</summary>
        public void Edit(string reference, string title, string priority = "normal") =>
            Ready[Ready.FindIndex(r => r.Ref == reference)] = (reference, title, priority);

        private SourceItem Item((string Ref, string Title, string Priority) r) =>
            new(r.Ref, r.Title, $"{r.Title}\n\nfrom the fake", $"https://fake.example/{r.Ref}", r.Priority, Tags.GetValueOrDefault(r.Ref));

        public string Kind => "fake";

        public IReadOnlyList<SourceSetting> Settings { get; } =
            [new("board", true, "which board"), new("label", false, "only items with it")];

        public string? CheckSettings(IReadOnlyDictionary<string, string> settings) =>
            settings.GetValueOrDefault("board") == "bad" ? "No such board" : null;

        private void Note(string call)
        {
            lock (Calls) Calls.Add(call);
            if (!Reachable) throw new SourceUnreachableException("the fake is down");
        }

        public async Task<SourcePull> PullAsync(BacklogSourceConfig source, CancellationToken ct)
        {
            Note("pull");
            var items = Ready.Where(r => !Leases.ContainsKey(r.Ref)).Select(Item).ToList();
            await PullAnswered.WaitAsync(ct);
            return new SourcePull(items, CompletePull);
        }

        public async Task<SourceClaim> ClaimAsync(BacklogSourceConfig source, string reference, string holder, BacklogLease? last, CancellationToken ct)
        {
            Note("claim " + reference);
            LastLease = last;
            if (NextClaim is { } next)
            {
                NextClaim = null;
                return next;
            }
            if (Leases.TryGetValue(reference, out var other) && other != holder)
                return new SourceClaim.Taken("someone else holds it");
            Leases[reference] = holder;
            await ClaimAnswered.WaitAsync(ct);
            return new SourceClaim.Claimed(new SourceLease("grant-" + reference, null, RenewEvery),
                Ready.Where(r => r.Ref == reference).Select(Item).FirstOrDefault());
        }

        public async Task<SourceRenewal> RenewAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct)
        {
            Note("renew " + reference);
            Renewing?.Invoke();
            await RenewalDone.WaitAsync(ct);
            return NextRenewal ?? new SourceRenewal.Renewed(new SourceLease(null, null, RenewEvery));
        }

        public TimeSpan RenewEvery { get; set; } = TimeSpan.FromMinutes(2);

        public Task<string> CompleteAsync(BacklogSourceConfig source, string reference, BacklogLease lease, CancellationToken ct)
        {
            Note("complete " + reference);
            Leases.Remove(reference);
            Ready.RemoveAll(r => r.Ref == reference);
            lock (Completed) Completed.Add(reference);
            return Task.FromResult("done");
        }

        public async Task<string> ReleaseAsync(BacklogSourceConfig source, string reference, BacklogLease lease, string why, CancellationToken ct)
        {
            Note("release " + reference);
            ReleaseAsked.TrySetResult();
            await Releasing.WaitAsync(ct);
            Leases.Remove(reference);
            lock (Released) Released.Add((reference, why));
            return "back to todo";
        }

        public string? StartNote(BacklogSourceConfig source, string reference, BacklogLease lease) =>
            $"\n\n[fake {reference} held as {lease.Grant}]";

        public int Count(string call)
        {
            lock (Calls) return Calls.Count(c => c == call || c.StartsWith(call + " ", StringComparison.Ordinal));
        }
    }

    private (BacklogService Service, BacklogSources Sources) NewBacklog(string? db = null, int maxRunning = 2, bool plansFirst = false)
    {
        var service = new BacklogService(new BacklogStore(db), _time, maxRunning, plansFirst)
        {
            NudgeOnChange = false,
            InstanceId = "daemon-1",
            Host = "box",
            IsLive = pid => _live.Contains(pid),
            ProjectRoot = Checkout,
        };
        service.Start = (item, title, cwd, ct) =>
        {
            _startedWith[item.Id] = item.Prompt;
            _live.Add("p-" + item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
        var sources = new BacklogSources(service, [_fake], _time) { PullOnAdd = false };
        return (service, sources);
    }

    private string Checkout(string project)
    {
        var dir = Path.Combine(_root, "checkouts", project);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static BacklogSourceConfig AddSource(BacklogSources sources, string project = "web", string board = "main")
    {
        var outcome = sources.Add("fake", project, project.ToUpperInvariant(), new Dictionary<string, string> { ["board"] = board }, new());
        Assert.Null(outcome.Reason);
        return outcome.Source!;
    }

    /// <summary>Its agent's closing word, as it gives it within its last turn.</summary>
    private static void SaysSolved(BacklogService service, string reference)
    {
        var item = Only(service, reference);
        Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, BacklogLanding.Landed, item.ProcessId));
    }

    private static BacklogItem Only(BacklogService s, string reference) => s.List().Single(i => i.Source?.Ref == reference);

    [Fact]
    public async Task Pull_ImportsEachReadyItemOnce_AndClaimsNothing()
    {
        var (service, sources) = NewBacklog(maxRunning: 1);
        service.SetPaused(null, true); // nothing starts: the import alone is under test
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "Fix the login", "high"));
        _fake.Ready.Add(("T-2", "Write the docs", "normal"));

        await sources.PullAsync(CancellationToken.None);
        await sources.PullAsync(CancellationToken.None);

        var items = service.List();
        Assert.Equal(2, items.Count);
        var t1 = Only(service, "T-1");
        Assert.Equal("web", t1.Project);
        Assert.Equal("Fix the login", t1.Title);
        Assert.Equal(BacklogPriority.High, t1.Priority);
        Assert.Equal(BacklogStates.Queued, t1.State);
        Assert.Equal(new BacklogSource("fake", "T-1", "https://fake.example/T-1", src.Id), t1.Source);
        Assert.Null(t1.Lease);
        Assert.Equal(0, _fake.Count("claim"));
        Assert.Equal(2, sources.StatusOf(src.Id).Imported);
    }

    [Fact]
    public async Task Claim_HappensJustBeforeTheStart_AndTheAgentIsToldAboutItsLease()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "Fix the login", "normal"));
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(0, _fake.Count("claim"));

        await service.TickAsync(CancellationToken.None);

        var item = Only(service, "T-1");
        Assert.Equal(BacklogStates.Running, item.State);
        Assert.Equal(1, _fake.Count("claim"));
        Assert.Equal($"beagleterm@box/{item.Id}", _fake.Leases["T-1"]);
        Assert.Equal(BacklogLease.Held, item.Lease!.State);
        Assert.Equal($"beagleterm@box/{item.Id}", item.Lease.Holder);
        Assert.Contains("[fake T-1 held as grant-T-1]", _startedWith[item.Id]);
        // The note goes to the terminal only; the stored prompt is the user's.
        Assert.DoesNotContain("grant-", item.Prompt);
    }

    [Fact]
    public async Task ClaimTakenElsewhere_SkipsTheItemQuietly_AndTheNextOneStarts()
    {
        var (service, sources) = NewBacklog(maxRunning: 1);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "high"));
        _fake.Ready.Add(("T-2", "second", "normal"));
        await sources.PullAsync(CancellationToken.None);
        _fake.Leases["T-1"] = "someone@else"; // taken in the source after it was queued here
        var removed = new List<string>();
        service.Removed = removed.Add;

        await service.TickAsync(CancellationToken.None);

        Assert.DoesNotContain(service.List(), i => i.Source?.Ref == "T-1");
        Assert.Single(removed);
        Assert.Equal(BacklogStates.Running, Only(service, "T-2").State);
        var status = sources.StatusOf(src.Id);
        Assert.Equal(1, status.Skipped);
        Assert.StartsWith("T-1", status.LastSkip);
        Assert.Empty(_fake.Released); // it never held the lease
    }

    [Fact]
    public async Task UnreachableSource_ItemWaitsUncounted_WithItsReason()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        _fake.Reachable = false;

        await service.TickAsync(CancellationToken.None);

        var item = Only(service, "T-1");
        Assert.Equal(BacklogStates.Queued, item.State);
        Assert.Equal(0, item.Attempts);
        Assert.StartsWith("source-unreachable:", item.Reason);
        Assert.Equal(BacklogWaits.RetryLater, service.WaitOf(item).Wait);
        Assert.Empty(_startedWith);

        _fake.Reachable = true;
        _time.Advance(BacklogService.SourceRetry + TimeSpan.FromSeconds(1));
        await service.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, Only(service, "T-1").State);
    }

    [Fact]
    public async Task SuccessfulExit_CompletesTheWork_AFailedOneReleasesIt()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        _fake.Ready.Add(("T-2", "second", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var t1 = Only(service, "T-1");
        var t2 = Only(service, "T-2");

        SaysSolved(service, "T-1");
        service.OnExited(t1.ProcessId!, 0);
        service.OnExited(t2.ProcessId!, 1);
        await sources.EndingsSettled();

        Assert.Equal(new[] { "T-1" }, _fake.Completed);
        Assert.Equal("T-2", Assert.Single(_fake.Released).Ref);
        Assert.Contains("exited with 1", _fake.Released[0].Why);
        Assert.Equal(BacklogLease.Completed, Only(service, "T-1").Lease!.State);
        Assert.Equal("done", Only(service, "T-1").Lease!.Note);
        Assert.Equal(BacklogLease.Released, Only(service, "T-2").Lease!.State);
    }

    /// <summary>A run's end its source could not be told of is told again, as what it was, and the item stays until then.</summary>
    [Theory]
    [InlineData(0, "complete")]
    [InlineData(1, "release")]
    public async Task AnEndTheSourceCouldNotBeTold_IsToldAgain(int exitCode, string told)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Reachable = false;
        if (exitCode == 0) SaysSolved(service, "T-1");
        service.OnExited(Only(service, "T-1").ProcessId!, exitCode);
        await sources.EndingsSettled();

        Assert.True(Only(service, "T-1").Lease!.IsHeld);
        Assert.Contains("told again", Only(service, "T-1").Lease!.Note);
        Assert.Equal(0, service.ClearEnded(null).Removed);

        _fake.Reachable = true;
        await sources.RenewAsync(CancellationToken.None); // before its time: not hammered
        await sources.EndingsSettled();
        Assert.Equal(1, _fake.Count(told));

        _time.Advance(BacklogSources.EndRetryFirst);
        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal(2, _fake.Count(told));
        Assert.Equal(exitCode == 0 ? BacklogLease.Completed : BacklogLease.Released, Only(service, "T-1").Lease!.State);
        Assert.Equal(1, service.ClearEnded(null).Removed);
    }

    [Fact]
    public async Task AnEndTheSourceIsNeverTold_IsGivenUpAfterADay_AndSaysSo()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Reachable = false;
        SaysSolved(service, "T-1");
        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        await sources.EndingsSettled();

        _time.Advance(BacklogSources.EndRetryFor);
        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal(BacklogLease.Released, Only(service, "T-1").Lease!.State);
        Assert.Contains("could not be given back", Only(service, "T-1").Lease!.Note);
    }

    [Theory]
    [InlineData("while it runs")]
    [InlineData("before the source is told")]
    public async Task WorkCalledNotSolved_IsGivenBack_ThoughItsAgentExitsWith0(string when)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var item = Only(service, "T-1");
        Assert.Contains($"bctl backlog done {item.Id} --given-up", _startedWith[item.Id]);
        if (when == "while it runs") Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, BacklogLanding.GivenUp));
        Assert.Equal(BacklogStates.Running, Only(service, "T-1").State);
        _fake.Reachable = when == "while it runs";
        service.OnExited(item.ProcessId!, 0);
        await sources.EndingsSettled();
        if (when != "while it runs")
        {
            Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, BacklogLanding.GivenUp));
            await sources.EndingsSettled(); // the word tells the source at once, which does not answer yet
            _fake.Reachable = true;
            _time.Advance(TimeSpan.FromHours(1));
            await sources.RenewAsync(CancellationToken.None);
            await sources.EndingsSettled();
        }

        Assert.Empty(_fake.Completed);
        Assert.Equal([("T-1", BacklogService.EndedUnsolved)], _fake.Released);
        Assert.Equal((BacklogStates.Finished, true, BacklogLease.Released), (Only(service, "T-1").State, Only(service, "T-1").Unsolved, Only(service, "T-1").Lease!.State));
        Assert.False(service.Retry(item.Id).Item!.Unsolved);
    }

    [Fact]
    public async Task WorkItsSourceCountsAsDone_IsNotCalledUnsolvedAfterwards_AndOneSolvedAfterAllIsCompleted()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var item = Only(service, "T-1");
        _fake.Reachable = false;
        service.SetLanding(item.Id, BacklogLanding.GivenUp);
        service.OnExited(item.ProcessId!, 0);
        await sources.EndingsSettled();
        Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, BacklogLanding.Landed));
        await sources.EndingsSettled(); // the word tells the source at once, which does not answer yet
        _fake.Reachable = true;
        _time.Advance(TimeSpan.FromHours(1));
        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal(new[] { "T-1" }, _fake.Completed);

        service.SetLanding(item.Id, BacklogLanding.GivenUp);
        Assert.False(Only(service, "T-1").Unsolved);
    }

    /// <summary>The decision to close the task and the word that it is not solved are one step each.</summary>
    [Theory]
    [InlineData("solved")]
    [InlineData("given up")]
    [InlineData("removed")]
    public async Task An_agent_that_exits_without_a_word_keeps_its_task_until_somebody_says_how_it_ended(string settled)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        await sources.EndingsSettled();
        var item = Only(service, "T-1");
        Assert.Equal((BacklogStates.Finished, true, false), (item.State, item.IsUnclosed, item.Succeeded));

        // Nobody else gets it meanwhile.
        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal((1, 0, 0), (_fake.Count("renew"), _fake.Count("complete"), _fake.Released.Count));
        Assert.Equal(0, service.ClearEnded(null).Removed);

        if (settled == "removed") service.Remove(item.Id);
        else Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, settled == "solved" ? BacklogLanding.Landed : BacklogLanding.GivenUp));
        await sources.EndingsSettled();
        Assert.Equal(settled == "solved" ? (1, 0) : (0, 1), (_fake.Completed.Count, _fake.Released.Count));
    }

    [Fact]
    public async Task OnceTheSourceIsBeingToldThatItIsDone_TheOppositeIsRefused()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var item = Only(service, "T-1");
        _fake.Reachable = false;
        SaysSolved(service, "T-1");
        service.OnExited(item.ProcessId!, 0);
        await sources.EndingsSettled();
        Assert.True(service.BeginCompleting(item.Id));
        Assert.Equal(BacklogService.Outcome.NotQueued, service.SetLanding(item.Id, BacklogLanding.GivenUp));
        service.CompletingOver(item.Id);
        Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, BacklogLanding.GivenUp));
        Assert.False(service.BeginCompleting(item.Id));
    }

    [Fact]
    public async Task RemovingAFinishedItemItsSourceWasNotToldOf_CompletesItsWork()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Reachable = false;
        var item = Only(service, "T-1");
        SaysSolved(service, "T-1");
        service.OnExited(item.ProcessId!, 0);
        await sources.EndingsSettled();

        _fake.Reachable = true;
        service.Remove(item.Id);
        await sources.EndingsSettled();
        Assert.Equal(new[] { "T-1" }, _fake.Completed);
        Assert.Empty(_fake.Released);
    }

    /// <summary>The next lease has the same holder: taken before the last one is given back, it would be let go with it.</summary>
    [Fact]
    public async Task AnItemIsNotClaimedAgain_WhileItsLastLeaseIsStillBeingGivenBack()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var item = Only(service, "T-1");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Releasing = release.Task;
        service.OnExited(item.ProcessId!, 1);

        var claims = _fake.Count("claim T-1");
        var early = await sources.ClaimAsync(item, CancellationToken.None);
        Assert.Null(early.Lease);
        Assert.StartsWith("source-busy:", early.Wait);
        Assert.Equal(claims, _fake.Count("claim T-1"));

        release.SetResult();
        await sources.EndingsSettled();
        Assert.True((await sources.ClaimAsync(item, CancellationToken.None)).Lease is { IsHeld: true });
    }

    /// <summary>The pass sees the agent's exit before it is reported: its work is done, not up for others again.</summary>
    [Theory]
    [InlineData(0, "complete", "release")]
    [InlineData(1, "release", "complete")]
    public async Task ARenewalPassThatSeesAnExitFirst_EndsTheLeaseByTheExit(int exitCode, string made, string not)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        service.Store.Put(Only(service, "T-1") with { State = BacklogStates.Finished, ExitCode = exitCode });

        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal((1, 0), (_fake.Count(made), _fake.Count(not)));
    }

    /// <summary>A renewal pass read an item that was waiting; by the time it gets to it, the item is being started.</summary>
    [Fact]
    public async Task ARenewalPass_DoesNotGiveBackTheLeaseOfAStartThatBeganMeanwhile()
    {
        var (service, sources) = NewBacklog(maxRunning: 1);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Ready.Add(("T-2", "second", "normal"));
        await sources.PullAsync(CancellationToken.None);
        var waiting = Only(service, "T-2") with
        {
            Lease = new BacklogLease("beagleterm@box/T-2", null, null, 120, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held),
        };
        service.Store.Put(waiting);
        Assert.Equal(["T-1", "T-2"], service.List().Select(i => i.Source!.Ref));
        _fake.Renewing = () => service.Store.Put(waiting with { State = BacklogStates.Starting });
        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));

        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal((1, 0), (_fake.Count("renew T-1"), _fake.Count("release")));
    }

    [Fact]
    public async Task RemovingARunningItem_ReleasesItsWork()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);

        Assert.Equal(BacklogService.Outcome.Done, service.Remove(Only(service, "T-1").Id));
        await sources.EndingsSettled();

        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Contains("removed", _fake.Released[0].Why);
    }

    /// <summary>
    /// A renewal pass is giving the queued item's lease back when its source is removed, and is answered before the removal is
    /// through. The other orders of an item's end are driven by tests/Statewalk/models/backlog-lease-end-race.kdl.
    /// </summary>
    [Fact]
    public async Task RemovingTheSourceOfAnItemBeingGivenBack_GivesItBackOnce()
    {
        var (service, sources) = NewBacklog();
        service.SetPaused(null, true);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        service.Store.Put(Only(service, "T-1") with
        {
            Lease = new BacklogLease("beagleterm@box/T-1", null, null, 120, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held),
        });
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Releasing = answer.Task;
        await sources.RenewAsync(CancellationToken.None);
        await _fake.ReleaseAsked.Task.WaitAsync(TestTimeouts.Hang);
        bool? answered = null;
        service.Removed = _ =>
        {
            answer.SetResult();
            answered = sources.EndingsSettled().Wait(TestTimeouts.Hang);
        };

        Assert.True(sources.Remove(src.Id).Removed);
        await sources.EndingsSettled();

        Assert.True(answered);
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    /// <summary>The release waits for a renewal under way, and by then the source it needs is out of the store.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // its item was taken out before it, while its agent worked
    public async Task RemovingTheSourceBeforeItWasTold_StillGivesTheTaskBack(bool itemFirst)
    {
        var (service, sources) = NewBacklog();
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.RenewalDone = renewed.Task;
        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        var renewal = sources.RenewAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("renew"));
        if (itemFirst) Assert.Equal(BacklogService.Outcome.Done, service.Remove(Only(service, "T-1").Id));
        else service.OnExited(Only(service, "T-1").ProcessId!, 1);

        Assert.True(sources.Remove(src.Id).Removed);
        renewed.SetResult();
        await renewal;
        await sources.EndingsSettled();

        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    /// <summary>Its agent exited with 0, and before the tracker can be told, the item is called not solved and leaves or is tried again.</summary>
    [Theory]
    [InlineData("said")]
    [InlineData("removed")]
    [InlineData("tried again")]
    public async Task NotSolved_SaidWhileItsEndWaitsForARenewal_IsKept(string then)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var item = Only(service, "T-1");
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.RenewalDone = renewed.Task;
        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        var renewal = sources.RenewAsync(CancellationToken.None);
        service.OnExited(item.ProcessId!, 0);
        Assert.Equal(BacklogService.Outcome.Done, service.SetLanding(item.Id, BacklogLanding.GivenUp));
        if (then == "removed") Assert.Equal(BacklogService.Outcome.Done, service.Remove(item.Id));
        if (then == "tried again") Assert.Equal(BacklogService.Outcome.Done, service.Retry(item.Id).Outcome);
        renewed.SetResult();
        await renewal;
        await sources.EndingsSettled();

        Assert.Empty(_fake.Completed);
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    /// <summary>The tracker could not be told, and the item that would have been told again is removed at that moment.</summary>
    [Fact]
    public async Task RemovingAnItemAsItsReleaseFails_StillGivesTheTaskBack()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var removed = BacklogService.Outcome.NotFound;
        service.Changed = item =>
        {
            if (item.Lease?.Note?.Contains("told again soon", StringComparison.Ordinal) != true) return;
            service.Changed = null;
            _fake.Reachable = true;
            removed = service.Remove(item.Id);
        };
        _fake.Reachable = false;

        service.OnExited(Only(service, "T-1").ProcessId!, 1);
        await sources.EndingsSettled();

        Assert.Equal(BacklogService.Outcome.Done, removed);
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    /// <summary>Started again while its lease is being given back; that is through before the start gets to its claim, which somebody else has won.</summary>
    [Fact]
    public async Task AStartThatWaitedForItsOldLease_DoesNotGiveItBackAgain()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Releasing = answer.Task;
        service.OnExited(Only(service, "T-1").ProcessId!, 1);
        await _fake.ReleaseAsked.Task.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(BacklogService.Outcome.Done, service.Retry(Only(service, "T-1").Id).Outcome);
        bool? answered = null;
        service.Changed = item =>
        {
            if (item.State != BacklogStates.Starting || !answer.TrySetResult()) return;
            answered = sources.EndingsSettled().Wait(TestTimeouts.Hang);
        };
        _fake.NextClaim = new SourceClaim.Taken("someone else holds it");

        await service.TickAsync(CancellationToken.None);
        await sources.EndingsSettled();

        Assert.True(answered);
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Empty(service.List());
    }

    [Fact]
    public async Task RemovingAQueuedImport_IsNotUndoneByTheNextPull()
    {
        var (service, sources) = NewBacklog();
        service.SetPaused(null, true);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);

        service.Remove(Only(service, "T-1").Id);
        await sources.PullAsync(CancellationToken.None);

        Assert.Empty(service.List());
        Assert.Contains("T-1", sources.List().Single(s => s.Id == src.Id).Dismissed);
        Assert.Empty(_fake.Released); // a queued item held nothing
    }

    /// <summary>Released, its task is ready again in the source: the next pull must not start a second agent on it.</summary>
    [Theory]
    [InlineData(null)] // still running
    [InlineData(1)]
    public async Task RemovingAStartedImport_IsNotUndoneByTheNextPull(int? exitCode)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        if (exitCode is { } code) service.OnExited(Only(service, "T-1").ProcessId!, code);

        Assert.Equal(BacklogService.Outcome.Done, service.Remove(Only(service, "T-1").Id));
        await sources.EndingsSettled();
        await sources.PullAsync(CancellationToken.None);

        Assert.Empty(service.List());
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    /// <summary>"Clear finished" and the limit on ended items forget a failed import too: its task is still ready there.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedImportThatIsForgotten_IsNotUndoneByTheNextPull(bool byTheLimit)
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await FailAsync(service, sources, "T-1");

        if (byTheLimit)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            service.Store.Put(Enumerable.Range(0, BacklogService.MaxEnded + 1).Select(n => Only(service, "T-1") with
            {
                Id = "x" + n, Source = null, State = BacklogStates.Finished, EndedAt = _time.GetUtcNow().UtcDateTime, Lease = null,
            }).ToArray());
            service.Store.Put(Only(service, "T-1") with { Id = "last", Source = null, State = BacklogStates.Running, ProcessId = "p-last", Lease = null });
            service.OnExited("p-last", 0);
        }
        else Assert.Equal(1, service.ClearEnded(null).Removed);

        Assert.DoesNotContain(service.List(), i => i.Source?.Ref == "T-1");
        await sources.PullAsync(CancellationToken.None);
        Assert.DoesNotContain(service.List(), i => i.Source?.Ref == "T-1");
    }

    /// <summary>A ref is one task in every source of its kind: another one, or the same one added again, must not bring it back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovedImport_IsNotBroughtBackByAnotherSource(bool addedAgain)
    {
        var (service, sources) = NewBacklog();
        var first = AddSource(sources);
        if (!addedAgain) AddSource(sources, board: "second");
        _fake.Ready.Add(("T-1", "first", "normal"));
        await FailAsync(service, sources, "T-1");
        if (addedAgain)
        {
            Assert.True(sources.Remove(first.Id).Removed);
            AddSource(sources);
        }

        Assert.Equal(BacklogService.Outcome.Done, service.Remove(Only(service, "T-1").Id));
        await sources.PullAsync(CancellationToken.None);

        Assert.Empty(service.List());
    }

    /// <summary>The terminal of a removed item goes on, so a source added after the removal must not start a second agent either.</summary>
    [Fact]
    public async Task ARemovedImport_IsNotBroughtBackByASourceAddedLater()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.Done, service.Remove(Only(service, "T-1").Id));
        await sources.EndingsSettled();

        AddSource(sources, board: "second");
        await sources.PullAsync(CancellationToken.None);

        Assert.Empty(service.List());
    }

    /// <summary>The pull had read the task as ready before the user took the item out.</summary>
    [Fact]
    public async Task AnImportRemovedWhileAPullIsUnderWay_IsNotAdded()
    {
        var (service, sources) = NewBacklog();
        service.SetPaused(null, true);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        var item = Only(service, "T-1");
        service.Remove(item.Id);

        BacklogService.Outcome Import() => service.AddFromSource(new BacklogService.AddRequest(item.Project, item.ProjectName, item.Agent,
            item.Prompt, item.Title, Cwd: null, item.Priority, Estimate: null, Desktop: null, item.Source));
        Assert.Equal(BacklogService.Outcome.Duplicate, Import());
        Assert.True(sources.Remove(src.Id).Removed);
        Assert.Equal(BacklogService.Outcome.NotFound, Import());
        Assert.Empty(service.List());
    }

    /// <summary>The run went well, but its tracker was not told: the task is not closed there.</summary>
    [Fact]
    public async Task RemovingAnImportWhoseTaskIsNotClosedYet_KeepsItOut()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Reachable = false;
        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        await sources.EndingsSettled();

        service.Remove(Only(service, "T-1").Id);
        await sources.EndingsSettled();
        _fake.Reachable = true;
        _fake.Leases.Clear(); // it ran out there
        await sources.PullAsync(CancellationToken.None);

        Assert.Empty(service.List());
    }

    /// <summary>Imports <paramref name="reference"/>, runs it and lets it fail; its task is ready again in the source.</summary>
    private static async Task FailAsync(BacklogService service, BacklogSources sources, string reference)
    {
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        service.OnExited(Only(service, reference).ProcessId!, 1);
        await sources.EndingsSettled();
    }

    /// <summary>Its task was closed there: ready once more, somebody opened it again.</summary>
    [Fact]
    public async Task RemovingAnImportThatFinishedWell_LetsItsTaskComeBack()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        SaysSolved(service, "T-1");
        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        await sources.EndingsSettled();
        service.SetPaused(null, true);
        _fake.Ready.Add(("T-1", "first", "normal"));

        service.Remove(Only(service, "T-1").Id);
        await sources.PullAsync(CancellationToken.None);

        Assert.Equal(BacklogStates.Queued, Only(service, "T-1").State);
    }

    [Fact]
    public async Task ACompletePull_DropsAQueuedItemNoLongerReady_AnIncompleteOneDoesNot()
    {
        var (service, sources) = NewBacklog();
        service.SetPaused(null, true);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        _fake.Ready.Add(("T-2", "second", "normal"));
        await sources.PullAsync(CancellationToken.None);

        _fake.Ready.RemoveAll(r => r.Ref == "T-1"); // closed or taken in the source
        _fake.CompletePull = false;
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(2, service.List().Count);

        _fake.CompletePull = true;
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal("T-2", Assert.Single(service.List()).Source!.Ref);
    }

    [Fact]
    public async Task ProjectPause_HoldsImportedItems_WithoutClaimingThem()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources, "web");
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        service.SetPaused("web", true);

        await service.TickAsync(CancellationToken.None);

        var item = Only(service, "T-1");
        Assert.Equal(BacklogStates.Queued, item.State);
        Assert.Equal(BacklogWaits.ProjectPaused, service.WaitOf(item).Wait);
        Assert.Equal(0, _fake.Count("claim"));
    }

    [Fact]
    public async Task NoSessionToStartIn_NothingIsClaimed()
    {
        var (service, sources) = NewBacklog();
        service.HasSession = () => false;
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);

        await service.TickAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);

        Assert.Equal(0, _fake.Count("claim"));
        var item = Only(service, "T-1");
        Assert.Equal(BacklogStates.Queued, item.State);
        Assert.Equal(BacklogWaits.NoSession, service.WaitOf(item).Wait);
    }

    [Fact]
    public async Task Renewal_RunsWhenDue_AndALostLeaseIsMarked()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);

        await sources.RenewAsync(CancellationToken.None);
        Assert.Equal(0, _fake.Count("renew")); // not due yet

        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        await sources.RenewAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("renew"));
        Assert.Equal(_time.GetUtcNow().UtcDateTime, Only(service, "T-1").Lease!.RenewedAt);

        _fake.NextRenewal = new SourceRenewal.Lost("someone else holds it");
        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        await sources.RenewAsync(CancellationToken.None);
        var lease = Only(service, "T-1").Lease!;
        Assert.Equal(BacklogLease.Lost, lease.State);
        Assert.Equal("someone else holds it", lease.Note);
        // The agent runs on; a lost lease is not completed or released at its end.
        Assert.Equal(BacklogStates.Running, Only(service, "T-1").State);
        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        await sources.EndingsSettled();
        Assert.Empty(_fake.Completed);
    }

    [Fact]
    public async Task AShortLease_IsRenewedAtTheSourcesOwnPace()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.RenewEvery = TimeSpan.FromSeconds(30);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        Assert.Equal(30, Only(service, "T-1").Lease!.RenewEverySeconds);

        _time.Advance(TimeSpan.FromSeconds(29));
        await sources.RenewAsync(CancellationToken.None);
        Assert.Equal(0, _fake.Count("renew"));
        _time.Advance(TimeSpan.FromSeconds(1));
        await sources.RenewAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("renew"));
        Assert.Equal(30, Only(service, "T-1").Lease!.RenewEverySeconds);
    }

    [Fact]
    public async Task ALeaseFromBeforeARestart_IsRenewedOnTheFirstPass()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, Only(service, "T-1").State);
        sources.Dispose();
        service.Dispose();

        _time.Advance(TimeSpan.FromSeconds(1)); // long before the lease is due
        var (_, sourcesAgain) = NewBacklog(db);
        await sourcesAgain.RenewAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("renew"));
        await sourcesAgain.RenewAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("renew"));
    }

    [Fact]
    public async Task AHeldLeaseOfAnItemNotRunning_IsReleased()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        // A restart caught it starting with its lease taken: simulate by writing that state.
        var item = Only(service, "T-1");
        service.Store.Put(item with
        {
            State = BacklogStates.Starting,
            Lease = new BacklogLease("beagleterm@box/" + item.Id, null, null, 120, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held),
        });
        sources.Dispose();
        service.Dispose();

        var (again, sourcesAgain) = NewBacklog(db);
        Assert.Equal(BacklogStates.Queued, Only(again, "T-1").State);
        await sourcesAgain.RenewAsync(CancellationToken.None);
        await sourcesAgain.EndingsSettled();

        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Equal(BacklogLease.Released, Only(again, "T-1").Lease!.State);
    }

    /// <summary>Its task would be offered to somebody else while an agent may be at work on it; and nobody would ever stop renewing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLeaseOfAStartNobodyCanBeSureOf_WaitsForTheUser(bool retry)
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        service.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Unsure("start-unsure: nobody knows"));
        await service.TickAsync(CancellationToken.None);
        // Nor does a restart settle it.
        sources.Dispose();
        service.Dispose();
        (service, sources) = NewBacklog(db);
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            await sources.RenewAsync(CancellationToken.None);
        }
        await sources.EndingsSettled();
        Assert.Empty(_fake.Released);
        Assert.Equal(0, _fake.Count("renew"));
        var item = Only(service, "T-1");
        Assert.Equal((BacklogStates.Failed, BacklogLease.Held), (item.State, item.Lease!.State));
        Assert.Equal(0, service.ClearEnded(null).Removed);

        if (retry)
        {
            Assert.Equal(BacklogService.Outcome.Done, service.Retry(item.Id).Outcome);
            await service.TickAsync(CancellationToken.None);
            Assert.Equal(BacklogStates.Running, Only(service, "T-1").State);
            Assert.True(_fake.LastLease!.IsHeld); // asked for again as its own
            return;
        }
        Assert.Equal(BacklogService.Outcome.Done, service.Remove(item.Id));
        await sources.EndingsSettled();
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    private BacklogItem QueuedButHeld(BacklogService service, string reference)
    {
        var item = Only(service, reference);
        _fake.Leases[reference] = "beagleterm@box/" + item.Id; // its source shows it as taken: by this very item
        service.Store.Put(item with
        {
            Lease = new BacklogLease("beagleterm@box/" + item.Id, null, null, 120, _time.GetUtcNow().UtcDateTime, null, BacklogLease.Held),
        });
        return Only(service, reference);
    }

    /// <summary>The first pass after a restart is a pull: the item it does not list is missing because of the item's own lease.</summary>
    [Fact]
    public async Task APull_KeepsAQueuedItemThatStillHasALeaseToGiveBack()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        QueuedButHeld(service, "T-1");

        await sources.PullAsync(CancellationToken.None);
        Assert.True(Only(service, "T-1").Lease!.IsHeld);

        await sources.RenewAsync(CancellationToken.None);
        await sources.EndingsSettled();
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Queued, Only(service, "T-1").State);
    }

    [Fact]
    public async Task AStart_TellsTheSourceOfTheLeaseTheItemStillHas_AndGivesItBackWhenTheWorkIsTaken()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        QueuedButHeld(service, "T-1");
        _fake.NextClaim = new SourceClaim.Taken("another task blocks it");

        await service.TickAsync(CancellationToken.None);

        Assert.True(_fake.LastLease is { IsHeld: true });
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Empty(service.List());
    }

    [Fact]
    public async Task AClaimThatWasNotAnswered_IsKeptAsHeld_AndGivenBack()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        var until = _time.GetUtcNow().UtcDateTime.AddMinutes(2);
        _fake.NextClaim = new SourceClaim.Unreachable("no answer", until);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Releasing = release.Task;

        await service.TickAsync(CancellationToken.None);

        var item = Only(service, "T-1");
        Assert.Equal((BacklogStates.Queued, BacklogLease.Held, until), (item.State, item.Lease!.State, item.Lease.ExpiresAt!.Value));
        release.SetResult();
        await sources.EndingsSettled();
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    /// <summary>The next daemon finds the item queued again, knows the lease for its own, and gives the task back.</summary>
    [Fact]
    public async Task ADaemonStoppedDuringAClaim_LeavesAnItemThatGivesTheTaskBack()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        _fake.ClaimAnswered = new TaskCompletionSource().Task;
        using var stop = new CancellationTokenSource();
        var start = service.TickAsync(stop.Token);
        Assert.Contains("T-1", _fake.Leases.Keys); // granted, and this daemon hears nothing more
        Assert.Null(_fake.LastLease); // its source is told what the item had before, not of the claim itself

        var (next, nextSources) = NewBacklog(db);
        await nextSources.PullAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Queued, Only(next, "T-1").State);
        await nextSources.RenewAsync(CancellationToken.None);
        await nextSources.EndingsSettled().WaitAsync(TestTimeouts.Hang);

        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Empty(_fake.Leases);
        Assert.Equal(BacklogLease.Released, Only(next, "T-1").Lease!.State);

        stop.Cancel();
        try { await start.WaitAsync(TestTimeouts.Hang); } catch (OperationCanceledException) { }
        await sources.EndingsSettled().WaitAsync(TestTimeouts.Hang);
    }

    private void Sql(string text)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "backlog.db")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = text;
        cmd.ExecuteNonQuery();
    }

    /// <summary>A claim nobody has on record would leave the work taken by nothing after a kill, so it is not made.</summary>
    [Fact]
    public async Task AClaimThatCannotBeRecorded_IsNotSent_AndIsMadeWhenSavingWorksAgain()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        // The start is recorded; the claim's record, the first with a lease, is not.
        Sql("CREATE TRIGGER full BEFORE UPDATE ON items WHEN NEW.item_json LIKE '%the claim is being made%' BEGIN SELECT RAISE(ABORT, 'no'); END;");

        await service.TickAsync(CancellationToken.None);
        Assert.Equal(0, _fake.Count("claim"));
        Assert.Empty(_startedWith);
        var item = Only(service, "T-1");
        Assert.Equal((BacklogStates.Queued, 0, (BacklogLease?)null), (item.State, item.Attempts, item.Lease));
        var (wait, text) = service.WaitOf(item);
        Assert.Equal(BacklogWaits.NotSaved, wait);
        Assert.StartsWith("Can't save the backlog", text);

        Sql("DROP TRIGGER full");
        await service.TickAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("claim"));
        Assert.Equal(BacklogStates.Running, Only(service, "T-1").State);
    }

    /// <summary>A source's own changes, and what a pull brings, are saved or not made.</summary>
    [Fact]
    public async Task ASourceThatCannotBeSaved_IsNeitherAddedNorRemoved_AndAPullGoesOnLater()
    {
        var (service, sources) = NewBacklog(Path.Combine(_root, "backlog.db"));
        service.SetPaused(null, true);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        const string sourcesFull = "CREATE TRIGGER full_a BEFORE INSERT ON sources BEGIN SELECT RAISE(ABORT, 'no'); END;" +
            "CREATE TRIGGER full_d BEFORE DELETE ON sources BEGIN SELECT RAISE(ABORT, 'no'); END;";
        Sql(sourcesFull);

        Assert.Equal("not-saved", sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "b" }, new()).Reason);
        Assert.Equal(new BacklogSources.RemoveOutcome(false, "not-saved", 0), sources.Remove(src.Id));
        Assert.Equal(BacklogService.Outcome.NotSaved, service.Remove(Only(service, "T-1").Id)); // its dismissal could not be kept
        Assert.Equal(src.Id, Assert.Single(sources.List()).Id);
        Assert.Empty(sources.List()[0].Dismissed);
        Assert.Single(service.List());

        // A pull that cannot queue what it found says so, and takes nothing for gone.
        Sql("DROP TRIGGER full_a; DROP TRIGGER full_d; CREATE TRIGGER full_i BEFORE INSERT ON items BEGIN SELECT RAISE(ABORT, 'no'); END;");
        _fake.Ready.Clear();
        _fake.Ready.Add(("T-2", "second", "normal"));
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal("T-1", Assert.Single(service.List()).Source!.Ref);
        Assert.StartsWith("Can't save the backlog", sources.StatusOf(src.Id).LastError);

        Sql("DROP TRIGGER full_i");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal("T-2", Assert.Single(service.List()).Source!.Ref);
        Assert.Null(sources.StatusOf(src.Id).LastError);
        Assert.True(sources.Remove(src.Id).Removed);
    }

    /// <summary>No lease is left on record for a claim that certainly was not granted: the next pull may drop the item.</summary>
    [Fact]
    public async Task AClaimThatWasNotMade_LeavesNoLeaseOnTheItem()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        _fake.NextClaim = new SourceClaim.Unreachable("it is down");

        await service.TickAsync(CancellationToken.None);
        await sources.EndingsSettled().WaitAsync(TestTimeouts.Hang);

        Assert.Null(Only(service, "T-1").Lease);
        Assert.Empty(_fake.Released);
    }

    /// <summary>A claim that is refused for now does not take away the lease the item still owes from its last run.</summary>
    [Fact]
    public async Task AClaimThatWasNotMade_PutsBackTheLeaseTheItemStillOwes()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Reachable = false;
        service.OnExited(Only(service, "T-1").ProcessId!, 1);
        await sources.EndingsSettled().WaitAsync(TestTimeouts.Hang);
        service.Retry(Only(service, "T-1").Id);
        var owed = Only(service, "T-1").Lease;
        _fake.NextClaim = new SourceClaim.Unreachable("it is down");

        await sources.ClaimAsync(Only(service, "T-1"), CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.True(owed is { IsHeld: true });
        Assert.Equal(owed, Only(service, "T-1").Lease);
    }

    [Fact]
    public async Task ARetry_KeepsTheLeaseItsLastRunStillOwes()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        _fake.Reachable = false;
        service.OnExited(Only(service, "T-1").ProcessId!, 1);
        await sources.EndingsSettled();

        service.Retry(Only(service, "T-1").Id);

        Assert.Equal(BacklogStates.Queued, Only(service, "T-1").State);
        Assert.True(Only(service, "T-1").Lease is { IsHeld: true });
    }

    /// <summary>A renewal may take a lapsed lease again: after the end, nothing would let it go.</summary>
    [Fact]
    public async Task AnEnd_WaitsForTheRenewalUnderWay()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.RenewalDone = renewed.Task;
        _time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        var pass = sources.RenewAsync(CancellationToken.None);
        Assert.Equal(1, _fake.Count("renew"));

        SaysSolved(service, "T-1");
        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        var ended = sources.EndingsSettled();
        Assert.False(ended.IsCompleted);
        Assert.Equal(0, _fake.Count("complete"));

        renewed.SetResult();
        await pass.WaitAsync(TestTimeouts.Hang);
        await ended.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, _fake.Count("complete"));
    }

    [Fact]
    public async Task RemovingASource_GivesBackWhatItsQueuedItemStillHolds()
    {
        var (service, sources) = NewBacklog();
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        QueuedButHeld(service, "T-1");

        Assert.Equal(1, sources.Remove(src.Id).Dropped);
        await sources.EndingsSettled();

        Assert.Empty(service.List());
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
    }

    [Fact]
    public void AddSource_IsCheckedByCoreAndAdapter()
    {
        var (_, sources) = NewBacklog();
        Assert.Equal("unknown-kind", sources.Add("jira", "web", "WEB", new Dictionary<string, string>(), new()).Reason);
        Assert.Equal("bad-settings", sources.Add("fake", "web", "WEB", new Dictionary<string, string>(), new()).Reason);
        Assert.Equal("bad-settings", sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "a", ["nope"] = "x" }, new()).Reason);
        Assert.Equal("bad-settings", sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "bad" }, new()).Reason);
        Assert.Equal("bad-agent", sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "a" }, new("codex")).Reason);
        Assert.Null(sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "a" }, new("agy")).Reason);
        Assert.Equal("duplicate", sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = " a " }, new()).Reason);
    }

    private static readonly BacklogTagRule[] HeliumThenNeon = [new("helium", "agy", "gemini-helium-high"), new("neon", "agy", "gemini-4-neon-high")];

    [Fact]
    public async Task ATasksTags_SayWhatItStartsOn_TheFirstRuleWins_AndWithoutOneTheSourceDoes()
    {
        var (service, sources) = NewBacklog();
        var board = new Dictionary<string, string> { ["board"] = "main" };
        Assert.Null(sources.Add("fake", "web", "WEB", board, new(Model: "opus", Effort: "high", Rules: HeliumThenNeon)).Reason);
        foreach (var reference in new[] { "T-1", "T-2", "T-3", "T-4" }) _fake.Ready.Add((reference, reference, "normal"));
        _fake.Tags["T-1"] = ["neon", "helium"];
        _fake.Tags["T-2"] = ["ui", "neon"];
        _fake.Tags["T-3"] = ["Helium"];

        await sources.PullAsync(CancellationToken.None);

        (string, string?, string?, bool) Start(string reference) => Only(service, reference) is var i ? (i.Agent, i.Model, i.Effort, service.MaySkipPermissions(i)) : default;
        Assert.Equal(("agy", "gemini-helium-high", null, true), Start("T-1"));
        Assert.Equal(("agy", "gemini-4-neon-high", null, true), Start("T-2"));
        Assert.Equal(("claude", "opus", "high", false), Start("T-3"));
        Assert.Equal(("claude", "opus", "high", false), Start("T-4"));
    }

    [Fact]
    public async Task ChangingASource_KeepsWhatItImported_AndCountsFromThenOn()
    {
        var (service, sources) = NewBacklog();
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);

        Assert.Null(sources.Update(src.Id, now => now with { Rules = HeliumThenNeon }, byUser: false).Reason);
        _fake.Ready.Add(("T-2", "second", "normal"));
        _fake.Tags["T-1"] = _fake.Tags["T-2"] = ["helium"];
        await sources.PullAsync(CancellationToken.None);

        Assert.Equal("claude", Only(service, "T-1").Agent);
        Assert.Equal("gemini-helium-high", Only(service, "T-2").Model);
        Assert.Equal("not-found", sources.Update("src_nope", now => now, byUser: true).Reason);
        Assert.Equal("bad-model", sources.Update(src.Id, now => now with { Model = "gemini-helium-high" }, byUser: true).Reason);
        Assert.Equal(2, Assert.Single(sources.List()).Rules.Count);
    }

    [Fact]
    public async Task ThatAgyAsks_IsEndedByTheUserOnly_AndCountsForWhatIsImportedToo()
    {
        var (service, sources) = NewBacklog();
        var src = sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "main" }, new(Rules: HeliumThenNeon), byUser: false).Source!;
        _fake.Ready.Add(("T-1", "first", "normal"));
        _fake.Tags["T-1"] = ["neon"];
        await sources.PullAsync(CancellationToken.None);
        Assert.True(service.MaySkipPermissions(Only(service, "T-1")));

        string? Change(Func<SourceStart, SourceStart> to, bool byUser = false) => sources.Update(src.Id, to, byUser).Reason;
        Assert.Null(Change(now => now with { AsksPermissions = true }));
        Assert.False(service.MaySkipPermissions(Only(service, "T-1")));
        Assert.Null(Change(now => now with { Agent = "agy" }));

        Assert.Equal("window-only", Change(now => now with { AsksPermissions = false }));
        // Nor by a second source of the tracker, or by the same one added again.
        Assert.True(sources.Add("fake", "web", "WEB", new Dictionary<string, string> { ["board"] = "other" }, new("agy"), byUser: false).Source!.AsksPermissions);
        Assert.Equal("window-only", sources.Remove(src.Id, byUser: false).Reason);
        Assert.False(service.MaySkipPermissions(Only(service, "T-1")));

        Assert.Null(Change(now => now with { AsksPermissions = false }, byUser: true));
        Assert.True(service.MaySkipPermissions(Only(service, "T-1")));
    }

    [Theory]
    [InlineData("", "agy", null)]
    [InlineData("two words", "agy", null)]
    [InlineData("argon", "agy", "gemini-4-argon-high")]
    [InlineData("x", "codex", null)]
    [InlineData("helium", "claude", null)]
    public void ARuleThatCouldNotWork_IsRefused(string tag, string agent, string? model)
    {
        var (_, sources) = NewBacklog();
        var board = new Dictionary<string, string> { ["board"] = "main" };
        Assert.Equal("bad-rules", sources.Add("fake", "web", "WEB", board, new(Rules: [HeliumThenNeon[0], new(tag, agent, model)])).Reason);
        Assert.Equal("bad-rules", sources.Add("fake", "web", "WEB", board,
            new(Rules: [.. Enumerable.Range(0, SourceStart.MaxRules + 1).Select(n => new BacklogTagRule("t" + n, "agy"))])).Reason);
    }

    [Fact]
    public async Task RemoveSource_RefusedWhileItRuns_DropsItsQueuedItems()
    {
        var (service, sources) = NewBacklog(maxRunning: 1);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "high"));
        _fake.Ready.Add(("T-2", "second", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);

        Assert.Equal("source-busy", sources.Remove(src.Id).Reason);

        service.OnExited(Only(service, "T-1").ProcessId!, 0);
        service.SetPaused(null, true);
        await sources.EndingsSettled();
        var removed = sources.Remove(src.Id);
        Assert.True(removed.Removed);
        Assert.Equal(1, removed.Dropped);
        // The finished one keeps its badge and link.
        Assert.Equal("T-1", Assert.Single(service.List()).Source!.Ref);
        Assert.Empty(sources.List());
    }

    [Fact]
    public async Task Sources_SurviveARestart()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        var src = AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        service.SetPaused(null, true);
        await sources.PullAsync(CancellationToken.None);
        service.Remove(Only(service, "T-1").Id);
        sources.Dispose();
        service.Dispose();

        var (_, again) = NewBacklog(db);
        var kept = Assert.Single(again.List());
        Assert.Equal(src.Id, kept.Id);
        Assert.Equal("main", kept.Setting("board"));
        Assert.Equal(new[] { "T-1" }, kept.Dismissed);
    }

    /// <summary>
    /// A live upgrade: the item ends while neither daemon may write to the source. Its lease stays held, and the daemon that
    /// serves next gives it back.
    /// </summary>
    [Fact]
    public async Task ALeaseWhoseItemEndsDuringAHandOver_IsGivenBackByTheDaemonThatServesNext()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (service, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var (next, nextSources) = NewBacklog(db);
        next.Hold();
        nextSources.Hold();

        Assert.True(await service.FreezeAsync(TestTimeouts.Hang));
        Assert.True(await sources.FreezeAsync(TestTimeouts.Hang));
        service.OnExited(Only(service, "T-1").ProcessId!, 1);
        await sources.EndingsSettled();
        Assert.Empty(_fake.Released);
        Assert.True(Only(service, "T-1").Lease!.IsHeld);
        service.Store.LetGo();

        nextSources.Thaw();
        next.ResumeAfterHandover();
        await nextSources.RenewAsync(CancellationToken.None);
        await nextSources.EndingsSettled();
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Equal(BacklogLease.Released, Only(next, "T-1").Lease!.State);
    }

    /// <summary>A lease being given back is finished first; one that takes too long calls the hand-over off.</summary>
    [Fact]
    public async Task AFreeze_WaitsForALeaseBeingGivenBack_AndGivesUpWhenItTakesTooLong()
    {
        var (service, sources) = NewBacklog();
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        await service.TickAsync(CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Releasing = release.Task;
        service.OnExited(Only(service, "T-1").ProcessId!, 1);

        Assert.False(await sources.FreezeAsync(TimeSpan.FromMilliseconds(20)));
        var freeze = sources.FreezeAsync(TestTimeouts.Hang);
        Assert.False(freeze.IsCompleted);
        release.SetResult();
        Assert.True(await freeze.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(BacklogLease.Released, Only(service, "T-1").Lease!.State);
    }

    // ---- the text of a task that is changed in its source (tests/Statewalk/models/checked/backlog-source-text.kdl) ---

    private static (string Title, string Prompt, string Priority) TaskOf(BacklogItem i) => (i.Title, i.Prompt, i.Priority);
    private static (string Title, string Prompt, string Priority) FakeTask(string title, string priority = "normal") => (title, $"{title}\n\nfrom the fake", priority);

    /// <summary>One task, imported; with <paramref name="plansFirst"/> planned too, so it is ready to run.</summary>
    private async Task<(BacklogService Service, BacklogSources Sources, string Id)> Imported(bool plansFirst = false)
    {
        var (service, sources) = NewBacklog(plansFirst: plansFirst);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        var id = Only(service, "T-1").Id;
        if (plansFirst) Plan(service, id, 0);
        return (service, sources, id);
    }

    private void Plan(BacklogService service, string id, int revision)
    {
        var at = _time.GetUtcNow().UtcDateTime;
        var plan = new WorkPlan { Summary = "change it", Touches = ["src"], CheckedCommit = new('a', 40), CheckedAt = at, Revision = 0, WrittenBy = "agent", WrittenAt = at };
        Assert.Equal((BacklogService.Outcome.Done, BacklogStates.Ready), service.SetPlan(id, plan, revision) is var (outcome, item, _) ? (outcome, item?.State) : default);
    }

    [Fact]
    public async Task APull_BringsAWaitingItemUpToItsTask()
    {
        var (service, sources, id) = await Imported();
        _fake.Edit("T-1", "second", "high");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(FakeTask("second", "high"), TaskOf(service.Store.Get(id)!));

        _fake.Edit("T-1", "third", "low");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(FakeTask("third", "low"), TaskOf(service.Store.Get(id)!));
        Assert.Single(service.List());
    }

    /// <summary>The limit is on what is imported: a task that was made less urgent is still followed, and no more are taken in.</summary>
    [Fact]
    public async Task ATaskBehindTheOnesThatMayBeImported_IsStillFollowed()
    {
        var (service, sources, id) = await Imported();
        for (var n = 0; n < BacklogSources.MaxImportPerPull; n++) _fake.Ready.Insert(0, ($"U-{n}", "urgent", "urgent"));
        _fake.Ready.Add(("T-2", "one too many", "low"));
        _fake.Edit("T-1", "second", "low");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(FakeTask("second", "low"), TaskOf(service.Store.Get(id)!));
        Assert.Equal(BacklogSources.MaxImportPerPull + 1, service.List().Count);
        Assert.DoesNotContain(service.List(), i => i.Source?.Ref == "T-2");
    }

    [Fact]
    public async Task ATaskChangedAfterARestart_IsStillFollowed()
    {
        var db = Path.Combine(_root, "backlog.db");
        var (first, sources) = NewBacklog(db);
        AddSource(sources);
        _fake.Ready.Add(("T-1", "first", "normal"));
        await sources.PullAsync(CancellationToken.None);
        first.Store.LetGo();

        var (service, after) = NewBacklog(db);
        _fake.Edit("T-1", "second");
        await after.PullAsync(CancellationToken.None);
        Assert.Equal(FakeTask("second"), TaskOf(Only(service, "T-1")));
    }

    [Fact]
    public async Task AChangedTask_LosesItsPlan_AndIsNoLongerReady()
    {
        var (service, sources, id) = await Imported(plansFirst: true);
        Assert.Equal(BacklogService.Outcome.Done, service.StartNext(id, 1).Outcome);
        _fake.Edit("T-1", "second");
        await sources.PullAsync(CancellationToken.None);

        var item = service.Store.Get(id)!;
        Assert.Equal((BacklogStates.Entered, null, null, 2), (item.State, item.Plan, item.StartAskedAt, item.PlanRevision));
        // One that was being written for the old text comes too late.
        Assert.Equal(BacklogService.Outcome.Changed, service.SetPlan(id, new WorkPlan
        {
            Summary = "old", Touches = ["src"], CheckedCommit = new('a', 40), CheckedAt = default, Revision = 0, WrittenBy = "agent", WrittenAt = default,
        }, 1).Outcome);
    }

    [Fact]
    public async Task AnotherPriorityAlone_KeepsThePlan()
    {
        var (service, sources, id) = await Imported(plansFirst: true);
        _fake.Edit("T-1", "first", "urgent");
        await sources.PullAsync(CancellationToken.None);
        var item = service.Store.Get(id)!;
        Assert.Equal((BacklogStates.Ready, BacklogPriority.Urgent, 1), (item.State, item.Priority, item.PlanRevision));
        Assert.NotNull(item.Plan);
    }

    /// <summary>The copy a move has made has the old text: the move must not take the item out here.</summary>
    [Fact]
    public async Task ATaskChangedWhileItsItemMoves_CountsAsEdited()
    {
        var (service, sources, id) = await Imported(plansFirst: true);
        Assert.Equal(BacklogService.Outcome.Done, service.HoldForMove(id, "move-1").Outcome);
        _fake.Edit("T-1", "second");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(BacklogService.Outcome.Edited, service.Remove(id, move: "move-1"));
    }

    [Theory]
    [InlineData("title")]
    [InlineData("prompt")]
    [InlineData("priority")]
    public async Task WhatWasChangedHere_Stays_AndTheRestFollowsTheTask(string field)
    {
        var (service, sources, id) = await Imported();
        service.Update(id, field == "priority" ? "low" : null, field == "title" ? "mine" : null, field == "prompt" ? "mine" : null);
        foreach (var (title, priority) in new[] { ("second", "high"), ("third", "urgent") })
        {
            _fake.Edit("T-1", title, priority);
            await sources.PullAsync(CancellationToken.None);
            var task = FakeTask(title, priority);
            Assert.Equal(field switch
            {
                "title" => task with { Title = "mine" },
                "prompt" => task with { Prompt = "mine" },
                _ => task with { Priority = "low" },
            }, TaskOf(service.Store.Get(id)!));
        }
        await service.TickAsync(CancellationToken.None);
        Assert.StartsWith(field == "prompt" ? "mine" : "third\n", _startedWith[id]);
    }

    [Fact]
    public async Task AnItemThatHasStarted_KeepsTheTextItsAgentWasGiven()
    {
        var (service, sources, id) = await Imported();
        await service.TickAsync(CancellationToken.None);
        _fake.Leases.Clear(); // listed as ready although it runs here
        _fake.Edit("T-1", "second", "high");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, FakeTask("first")), (service.Store.Get(id)!.State, TaskOf(service.Store.Get(id)!)));
    }

    /// <summary>The answer was made before the change, and the start that came between has read the task since.</summary>
    [Fact]
    public async Task AnAnswerOlderThanTheItem_DoesNotBringTheOldTextBack()
    {
        var (service, sources, id) = await Imported();
        service.Start = (_, _, _, _) => Task.FromResult(BacklogStartResult.Failed("no terminal"));
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.PullAnswered = answered.Task;
        var pull = sources.PullAsync(CancellationToken.None);
        _fake.Edit("T-1", "second");
        await service.TickAsync(CancellationToken.None);
        await sources.EndingsSettled();
        answered.SetResult();
        await pull.WaitAsync(TestTimeouts.Hang);
        Assert.Equal((BacklogStates.Queued, FakeTask("second")), (service.Store.Get(id)!.State, TaskOf(service.Store.Get(id)!)));
    }

    [Fact]
    public async Task AStart_ReadsTheTaskOnceMore()
    {
        var (service, _, id) = await Imported();
        _fake.Edit("T-1", "second", "high");
        await service.TickAsync(CancellationToken.None);
        Assert.Equal((BacklogStates.Running, FakeTask("second", "high")), (service.Store.Get(id)!.State, TaskOf(service.Store.Get(id)!)));
        Assert.StartsWith("second\n", _startedWith[id]);
    }

    [Fact]
    public async Task AStartThatFindsAnotherTask_PutsAPlannedItemBackForANewPlan()
    {
        var (service, sources, id) = await Imported(plansFirst: true);
        var states = new List<string>();
        service.Changed = i => { if (states.LastOrDefault() != i.State) states.Add(i.State); };
        _fake.Edit("T-1", "second");
        await service.TickAsync(CancellationToken.None);
        await sources.EndingsSettled();

        var item = service.Store.Get(id)!;
        Assert.Empty(_startedWith);
        Assert.Equal([BacklogStates.Starting, BacklogStates.Entered], states); // never shown as ready
        Assert.Equal((FakeTask("second"), null, 0), (TaskOf(item), item.Plan, item.Attempts));
        Assert.Equal("T-1", Assert.Single(_fake.Released).Ref);
        Assert.Null(item.NotBefore);

        Plan(service, id, 2);
        await service.TickAsync(CancellationToken.None);
        Assert.StartsWith("second\n", _startedWith[id]);
    }

    /// <summary>
    /// Imported by a build that kept no record: whether text that differs is the user's or only old can't be told, so it stays. What
    /// matches the task follows it from then on.
    /// </summary>
    [Fact]
    public async Task AnItemWithoutARecord_FollowsOnlyWhatMatchesItsTask()
    {
        var (service, sources, id) = await Imported();
        service.Store.Put(service.Store.Get(id)! with { SourceSaid = null, Title = "perhaps mine" });
        await sources.PullAsync(CancellationToken.None);
        _fake.Edit("T-1", "second", "high");
        await sources.PullAsync(CancellationToken.None);
        Assert.Equal(FakeTask("second", "high") with { Title = "perhaps mine" }, TaskOf(service.Store.Get(id)!));

        service.Store.Put(service.Store.Get(id)! with { SourceSaid = null });
        _fake.Edit("T-1", "third");
        await service.TickAsync(CancellationToken.None);
        Assert.StartsWith("second\n", _startedWith[id]);
    }
}
