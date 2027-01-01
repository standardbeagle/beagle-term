using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The background fetch (statewalk model <c>backlog-fetch</c>, which goes through its orders): over the host's git with a remote that sends
/// slowly, and with a git of the test's own where a time or a file is what matters.
/// </summary>
public sealed class BacklogFetchTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-fetch");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 31, 16, 25, 0, TimeSpan.Zero));
    private string Remote => _temp.File("remote.git");
    private string Checkout => _temp.File("app");
    private string Packs => Path.Combine(Checkout, ".git", "objects", "pack");

    public void Dispose() => _temp.Dispose();

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = Bound, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private async Task Empty() => await Git(_temp.Path, "init", "-q", "-b", "main", Checkout);

    /// <summary>
    /// A remote with 1.5 MB to send, in pieces with a pause between them, and a checkout that has nothing of it. With <paramref name="stall"/>
    /// it sends the first pieces and then nothing.
    /// </summary>
    private async Task<string> SlowRemote(bool stall = false)
    {
        var other = _temp.File("other");
        await Git(_temp.Path, "init", "-q", "-b", "main", other);
        var bytes = new byte[1_500_000];
        new Random(1).NextBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(other, "big"), bytes);
        await Git(other, "add", "big");
        await Git(other, "commit", "-q", "-m", "big");
        await Git(_temp.Path, "clone", "-q", "--bare", other, Remote);
        await Empty();
        await Git(Checkout, "remote", "add", "origin", Remote);
        // So few objects would be unpacked one by one.
        await Git(Checkout, "config", "fetch.unpackLimit", "1");
        var script = _temp.File("slow.sh").Replace('\\', '/');
        await File.WriteAllTextAsync(script, "n=0\ngit upload-pack \"$@\" | while :; do\n  dd bs=32768 count=1 2>/dev/null > \"$0.part\"\n  [ -s \"$0.part\" ] || break\n  cat \"$0.part\" || break\n"
            + (stall ? "  n=$((n+1)); [ $n -lt 12 ] || sleep 30\n" : "") + "  sleep 0.05\ndone\n");
        await Git(Checkout, "config", "remote.origin.uploadpack", $"sh '{script}'");
        return await Git(other, "rev-parse", "HEAD");
    }

    private string[] Temporary() => [.. Directory.EnumerateFiles(Packs, "tmp_*").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_download_that_takes_longer_than_the_answer_goes_on_until_it_is_here()
    {
        var tip = await SlowRemote();
        var fetch = new BacklogFetch(TimeProvider.System) { Answer = TimeSpan.FromSeconds(1) };

        Assert.Equal(FetchResult.Late, await fetch.FetchAsync(Checkout, "main", CancellationToken.None));
        using var bound = new CancellationTokenSource(Bound);
        FetchResult result;
        while ((result = await fetch.FetchAsync(Checkout, "main", bound.Token)) == FetchResult.Late) await Task.Delay(50, bound.Token);

        Assert.Equal(FetchResult.Done, result);
        Assert.Equal(tip, await Git(Checkout, "rev-parse", "refs/remotes/origin/main"));
        Assert.Empty(Temporary());
    }

    [Fact]
    public async Task One_that_is_ended_while_it_hangs_leaves_nothing()
    {
        await SlowRemote(stall: true);
        var fetch = new BacklogFetch(TimeProvider.System) { Answer = Bound };
        var asked = fetch.FetchAsync(Checkout, "main", CancellationToken.None);
        using var bound = new CancellationTokenSource(Bound);
        while (!Temporary().Any(f => new FileInfo(Path.Combine(Packs, f)).Length > 0)) await Task.Delay(20, bound.Token);
        fetch.EndAll();
        Assert.Equal(FetchResult.Failed, await asked.WaitAsync(Bound));
        Assert.Empty(Temporary());
    }

    // ---- with a git of the test's own ------------------------------------------------------------------------------

    private int _started;
    private TaskCompletionSource<ProcessRunner.BoundedResult> _git = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly ProcessRunner.BoundedResult Fine = new("", "", 0, false, false), Hung = new("", "", -1, false, true);

    private BacklogFetch Own(Action? writes = null) => new(_time)
    {
        Download = (_, _, _, _) =>
        {
            writes?.Invoke();
            Interlocked.Increment(ref _started);
            return _git.Task;
        },
    };

    private Task<FetchResult> Ask(BacklogFetch fetch, string branch = "main", CancellationToken ct = default) => fetch.FetchAsync(Checkout, branch, ct);

    private async Task Started(int count)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (Volatile.Read(ref _started) < count) await Task.Delay(5, bound.Token);
    }

    [Fact]
    public async Task A_second_caller_joins_and_one_that_gives_up_ends_nothing()
    {
        await Empty();
        var fetch = Own();
        using var impatient = new CancellationTokenSource();
        var first = Ask(fetch, ct: impatient.Token);
        await Started(1);
        var second = Ask(fetch);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        _git.SetResult(Fine);
        Assert.Equal(FetchResult.Done, await second.WaitAsync(Bound));
        Assert.Equal(1, _started);
    }

    [Fact]
    public async Task Another_branch_of_the_repository_waits_for_its_turn()
    {
        await Empty();
        var fetch = Own();
        var main = Ask(fetch);
        await Started(1);
        var other = Ask(fetch, "release");
        Assert.Equal(1, _started);
        _git.SetResult(Fine);
        Assert.Equal(FetchResult.Done, await main.WaitAsync(Bound));
        Assert.Equal(FetchResult.Done, await other.WaitAsync(Bound));
        Assert.Equal(2, _started);
    }

    [Fact]
    public async Task Each_failure_waits_twice_as_long_up_to_an_hour_and_what_repeats_is_told()
    {
        await Empty();
        _git.SetResult(Hung);
        var fetch = Own();
        var since = _time.GetUtcNow();
        Assert.Equal(FetchResult.Failed, await Ask(fetch));
        Assert.Empty(fetch.TroublesIn(Checkout));
        foreach (var (wait, n) in new[] { 1, 2, 4, 8, 16, 32, 60, 60 }.Select((w, i) => (TimeSpan.FromMinutes(w), i + 1)))
        {
            _time.Advance(wait - TimeSpan.FromSeconds(1));
            Assert.Equal(FetchResult.Failed, await Ask(fetch));
            Assert.Equal(n, _started);
            _time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(FetchResult.Failed, await Ask(fetch));
            Assert.Equal(n + 1, _started);
        }
        Assert.Equal(new FetchTrouble("main", since, 9, _time.GetUtcNow() + TimeSpan.FromHours(1)), Assert.Single(fetch.TroublesIn(Checkout)));

        _git = new();
        _git.SetResult(Fine);
        fetch.TryAnew(Checkout);
        Assert.Equal(FetchResult.Done, await Ask(fetch));
        Assert.Empty(fetch.TroublesIn(Checkout));
    }

    [Theory]
    [InlineData("ref")]
    [InlineData("fetch")]
    [InlineData("merge")]
    public async Task It_does_not_wait_once_the_remote_was_reached_another_way(string how)
    {
        await Empty();
        await Git(Checkout, "commit", "-q", "--allow-empty", "-m", "one");
        DateTime? merged = null;
        _git.SetResult(Hung);
        var fetch = new BacklogFetch(_time, _ => merged) { Download = (_, _, _, _) => { _started++; return _git.Task; } };
        await Ask(fetch);
        await Ask(fetch);
        Assert.Equal(1, _started);
        if (how == "ref") await Git(Checkout, "update-ref", "refs/remotes/origin/main", "HEAD");
        else if (how == "fetch") await File.WriteAllTextAsync(Path.Combine(Checkout, ".git", "FETCH_HEAD"), "");
        else merged = new DateTime(2026, 12, 31, 16, 30, 0, DateTimeKind.Utc);
        await Ask(fetch);
        Assert.Equal(2, _started);
        await Ask(fetch);
        Assert.Equal(2, _started);
    }

    [Fact]
    public async Task Only_what_this_try_left_goes()
    {
        await Empty();
        await File.WriteAllTextAsync(Path.Combine(Packs, "tmp_pack_before"), "x");
        _git.SetResult(Hung);
        var fetch = Own(() =>
        {
            foreach (var name in new[] { "tmp_pack_mine", "pack-1.pack" })
            {
                File.WriteAllText(Path.Combine(Packs, name), "x");
                // As git makes them.
                File.SetAttributes(Path.Combine(Packs, name), FileAttributes.ReadOnly);
            }
        });
        Assert.Equal(FetchResult.Failed, await Ask(fetch));
        Assert.Equal(["tmp_pack_before"], Temporary());
        Assert.True(File.Exists(Path.Combine(Packs, "pack-1.pack")));
        File.SetAttributes(Path.Combine(Packs, "pack-1.pack"), FileAttributes.Normal);
    }

    [Fact]
    public async Task Another_gits_file_that_is_new_since_the_try_began_stays_while_it_is_open()
    {
        await Empty();
        _git.SetResult(Hung);
        FileStream? others = null;
        var fetch = Own(() => others = new FileStream(Path.Combine(Packs, "tmp_pack_others"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite));
        Assert.Equal(FetchResult.Failed, await Ask(fetch));
        await others!.DisposeAsync();
        Assert.Equal(["tmp_pack_others"], Temporary());
    }

    /// <summary>A git that packs closes its files before it names them, so that nobody has them open says nothing.</summary>
    [Theory]
    [InlineData("objects/pack/tmp_idx_others")]
    [InlineData("gc.pid")]
    [InlineData("objects/maintenance.lock")]
    public async Task Nothing_goes_while_another_git_packs(string sign)
    {
        await Empty();
        _git.SetResult(Hung);
        var fetch = Own(() =>
        {
            File.WriteAllText(Path.Combine(Packs, "tmp_pack_others"), "x");
            File.WriteAllText(Path.Combine(Checkout, ".git", sign), "x");
        });
        Assert.Equal(FetchResult.Failed, await Ask(fetch));
        Assert.Contains("tmp_pack_others", Temporary());
        Assert.True(File.Exists(Path.Combine(Checkout, ".git", sign)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_user_wants_or_fetches_while_a_try_hangs_counts_for_the_next(bool wants)
    {
        await Empty();
        var fetch = Own();
        var asked = Ask(fetch);
        await Started(1);
        if (wants) fetch.TryAnew(Checkout);
        else await File.WriteAllTextAsync(Path.Combine(Checkout, ".git", "FETCH_HEAD"), "");
        _git.SetResult(Hung);
        Assert.Equal(FetchResult.Failed, await asked.WaitAsync(Bound));
        await Ask(fetch);
        Assert.Equal(2, _started);
        await Ask(fetch);
        Assert.Equal(2, _started);
    }

    [Fact]
    public async Task What_is_known_of_a_branch_is_an_answer_while_another_is_fetched()
    {
        await Empty();
        _git.SetResult(Fine);
        var fetch = Own();
        Assert.Equal(FetchResult.Done, await Ask(fetch, "release"));
        _git = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var main = Ask(fetch);
        await Started(2);
        Assert.Equal(FetchResult.Done, await Ask(fetch, "release").WaitAsync(Bound));
        _git.SetResult(Fine);
        await main.WaitAsync(Bound);
        Assert.Equal(2, _started);
    }

    [Fact]
    public async Task One_that_waited_for_its_turn_is_answered_as_soon_as_any_other()
    {
        await Empty();
        var fetch = Own();
        var main = Ask(fetch);
        await Started(1);
        var other = Ask(fetch, "release");
        _time.Advance(fetch.Answer - TimeSpan.FromSeconds(1));
        var first = _git;
        _git = new(TaskCreationOptions.RunContinuationsAsynchronously);
        first.SetResult(Fine);
        Assert.Equal(FetchResult.Done, await main.WaitAsync(Bound));
        await Started(2);
        // Less than a whole wait of its own, however late it looks at the clock.
        using var bound = new CancellationTokenSource(Bound);
        for (var i = 0; i < 10 && !other.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(200, bound.Token);
        }
        Assert.Equal(FetchResult.Late, await other.WaitAsync(Bound));
        _git.SetResult(Fine);
    }

    [Fact]
    public async Task A_branch_nobody_asks_for_any_more_is_not_told_for_ever()
    {
        await Empty();
        _git.SetResult(Hung);
        var fetch = Own();
        await Ask(fetch);
        _time.Advance(BacklogFetch.Every);
        await Ask(fetch);
        Assert.Single(fetch.TroublesIn(Checkout));
        _time.Advance(2 * BacklogFetch.LongestWait);
        Assert.Empty(fetch.TroublesIn(Checkout));
    }

    [Fact]
    public async Task What_comes_after_the_try_has_ended_stays()
    {
        await Empty();
        var packs = GitTempPacks.Before(Path.Combine(Checkout, ".git"));
        await File.WriteAllTextAsync(Path.Combine(Packs, "tmp_pack_mine"), "12345");
        var removed = packs.RemoveNewAsync();
        await File.WriteAllTextAsync(Path.Combine(Packs, "tmp_pack_later"), "x");
        Assert.Equal((1, 5L), await removed);
        Assert.Equal(["tmp_pack_later"], Temporary());
    }

    [Fact]
    public async Task What_an_earlier_version_left_is_removed_once_it_is_a_day_old()
    {
        await Empty();
        foreach (var (name, age) in new[] { ("tmp_pack_old", 25), ("tmp_pack_open", 25), ("tmp_pack_new", 23) })
        {
            await File.WriteAllTextAsync(Path.Combine(Packs, name), "12345");
            File.SetLastWriteTimeUtc(Path.Combine(Packs, name), DateTime.UtcNow.AddHours(-age));
        }
        using var open = new FileStream(Path.Combine(Packs, "tmp_pack_open"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.Equal((1, 5L), GitTempPacks.RemoveOld(Path.Combine(Checkout, ".git"), BacklogFetch.OldAfter));
        Assert.Equal(["tmp_pack_new", "tmp_pack_open"], Temporary());

        // The fetch does that before it begins.
        open.Dispose();
        _git.SetResult(Fine);
        Assert.Equal(FetchResult.Done, await Ask(Own()));
        Assert.Equal(["tmp_pack_new"], Temporary());
    }

    [Fact]
    public async Task The_newest_merge_known_is_of_this_repository_alone()
    {
        var at = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var file = _temp.File("merged.json");
        MergedBranch Merge(string repository, int number, DateTime when) => new(repository, "b" + number, new string('a', 40), null, number, when);
        await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(new[] { Merge(Remote, 1, at.AddHours(1)), Merge(Checkout, 2, at), Merge(Checkout, 3, at.AddHours(-1)) }));
        Assert.Equal(at, new MergedBranches(file, _time).LastIn(Checkout));
        Assert.Null(new MergedBranches(file, _time).LastIn(Packs));
    }
}
