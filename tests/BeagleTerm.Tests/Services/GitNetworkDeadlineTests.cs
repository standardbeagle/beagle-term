using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>When a fetch, pull or push ends by itself: over the host's git with a remote that sends slowly, on a clock of the test's own.</summary>
public sealed class GitNetworkDeadlineTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("git-deadline");
    private readonly FakeTimeProvider _time = new();
    private readonly SlowRemote _slow;

    public GitNetworkDeadlineTests() => _slow = new SlowRemote(_temp.Path);
    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADownloadThatGetsOn_TakesAsLongAsItTakes(bool pull)
    {
        var tip = await _slow.Create();
        if (pull)
        {
            await SlowRemote.Git(_slow.Checkout, "config", "branch.main.remote", "origin");
            await SlowRemote.Git(_slow.Checkout, "config", "branch.main.merge", "refs/heads/main");
        }
        var began = _time.GetUtcNow();
        // A minute goes by each time git says something.
        var git = new GitBranchService { Clock = _time, Heard = () => _time.Advance(TimeSpan.FromMinutes(1)) };

        var result = pull ? await git.Pull(_slow.Checkout) : await git.Fetch(_slow.Checkout);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(tip, await SlowRemote.Git(_slow.Checkout, "rev-parse", pull ? "HEAD" : "refs/remotes/origin/main"));
        Assert.True(_time.GetUtcNow() - began > GitServiceBase.TransferQuiet, "git wrote too seldom for this to prove anything");
        Assert.DoesNotContain('%', result.Stderr);
    }

    [Fact]
    public async Task OneThatHangs_IsEnded_SaysWhy_AndLeavesNothing()
    {
        await _slow.Create(stall: true);
        var fetch = new GitBranchService { Clock = _time }.Fetch(_slow.Checkout);
        await _slow.PartIsHere();
        using var bound = TestTimeouts.HangToken();
        // Less than the limit at a time: what git writes meanwhile counts.
        while (!fetch.IsCompleted)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(20, bound.Token);
        }

        var result = await fetch;
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("Git got no further for 5 minutes and was ended.", result.PublicError);
        Assert.Empty(_slow.Temporary());
    }

    [Fact]
    public async Task OneThatIsCancelled_LeavesNothing()
    {
        await _slow.Create(stall: true);
        using var cancel = new CancellationTokenSource();
        var fetch = new GitBranchService().Fetch(_slow.Checkout, ct: cancel.Token);
        await _slow.PartIsHere();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch.WaitAsync(TestTimeouts.Hang));
        Assert.Empty(_slow.Temporary());
    }

    [Fact]
    public async Task OnlyWhatSaysHowItGetsOn_MayBeEndedForSayingNothing()
    {
        var calls = new List<string[]>();
        var git = new GitBranchService((_, args, _, _) => { calls.Add([.. args]); return Task.FromResult(("", "", 0)); });
        await git.Fetch("/work/x");
        await git.Pull("/work/x");
        await git.Push("/work/x");
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c =>
        {
            Assert.Equal(GitServiceBase.TransferQuiet, GitServiceBase.QuietFor(c));
            Assert.Equal(GitServiceBase.TransferTimeout, GitServiceBase.TimeoutFor(c));
        });
        Assert.All<string[]>([["fetch"], ["pull", "--rebase"], ["push", "--force-with-lease=a:b"], ["push", "--dry-run"], ["clone"], ["status"]],
            c => Assert.Null(GitServiceBase.QuietFor(c)));
        Assert.Equal(GitServiceBase.LeasedPushTimeout, GitServiceBase.TimeoutFor(["push", "--force-with-lease=a:b"]));
    }

    [Fact]
    public void WhatGitSaysOfItsProgress_IsNotPartOfWhatWentWrong()
    {
        const string said = "remote: Enumerating objects: 20, done.        \nremote: Counting objects:  50% (10/20)        \rremote: Counting objects: 100% (20/20), done.        \n"
            + "remote: Total 20 (delta 0), reused 0 (delta 0), pack-reused 0 (from 0)        \nremote: Look at https://example.com/pr/1\n"
            + "Empfange Objekte:  45% (9/20), 1.20 MiB | 3.00 MiB/s\rfatal: early EOF\nerror: RPC failed; curl 56\r\n";
        Assert.Equal("remote: Look at https://example.com/pr/1\nfatal: early EOF\nerror: RPC failed; curl 56\n", GitServiceBase.WithoutProgress(said));
    }
}
