using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>Push against a real remote: it takes exactly what the user saw, and a commit nobody here saw is never lost unsaid.</summary>
public sealed class GitHistoryPushServiceTests
{
    private readonly GitHistoryPushService _push = new();

    [SkippableFact]
    public async Task RewrittenCommits_ReplaceTheUsersOwn_InOnePush()
    {
        using var repo = Pushed();
        var tip = repo.Git("rev-parse", "HEAD");
        repo.Git("commit", "-q", "--amend", "-m", "b, said better");

        var copy = (await Copy(repo))!;

        Assert.Equal(("origin/feature", tip, 1, 1, 0, false), (copy.Name, copy.Tip, copy.Adds, copy.Replaces, copy.Unseen, copy.IsDefault));
        Assert.Equal(new HistoryReplaced(tip, "b", "Test", true), Assert.Single(copy.Commits));
        Assert.Null((await Push(repo, copy)).Refusal);
        Assert.Equal(repo.Git("rev-parse", "HEAD"), There(repo));
        Assert.Null(await Copy(repo));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)] // what defeats a lease without a commit
    public async Task SomebodyPushedMeanwhile_NothingHappens(bool fetched)
    {
        using var repo = Pushed();
        repo.Git("commit", "-q", "--amend", "-m", "b, said better");
        var copy = (await Copy(repo))!;
        var theirs = SomebodyPushes(repo);
        if (fetched) repo.Git("fetch", "-q", "origin");

        var pushed = await Push(repo, copy);

        Assert.Equal(HistoryPushRefusal.RemoteMoved, pushed.Refusal);
        Assert.Equal(theirs, There(repo));
    }

    [SkippableFact]
    public async Task CommitsNeverInTheBranchHere_AreNamedFirst()
    {
        using var repo = Pushed();
        var theirs = SomebodyPushes(repo);
        repo.Git("fetch", "-q", "origin");
        // Only new commits there: that is a pull.
        Assert.Null(await Copy(repo));

        repo.Git("commit", "-q", "--amend", "-m", "b, said better");
        var copy = (await Copy(repo))!;

        Assert.Equal((1, 2, 1), (copy.Adds, copy.Replaces, copy.Unseen));
        Assert.Equal([(theirs, false), (copy.Commits[1].Hash, true)], copy.Commits.Select(c => (c.Hash, c.Seen)));
    }

    [SkippableFact]
    public async Task WithoutAReflog_EveryReplacedCommitIsUnseen()
    {
        using var repo = Pushed();
        repo.Git("commit", "-q", "--amend", "-m", "b, said better");
        repo.Git("reflog", "expire", "--expire=now", "--all");

        Assert.Equal(1, (await Copy(repo))!.Unseen);
    }

    [SkippableFact]
    public async Task ADroppedLastCommit_CanBePushed()
    {
        using var repo = Pushed();
        repo.Git("reset", "-q", "--hard", "HEAD~1");

        var copy = (await Copy(repo))!;

        Assert.Equal((0, 1, 0), (copy.Adds, copy.Replaces, copy.Unseen));
        Assert.Null((await Push(repo, copy)).Refusal);
        Assert.Equal(repo.Git("rev-parse", "HEAD"), There(repo));
    }

    [SkippableFact]
    public async Task ACommitMadeAfterTheLook_IsNotPushed()
    {
        using var repo = Pushed();
        repo.Git("commit", "-q", "--amend", "-m", "b, said better");
        var (copy, head, before) = ((await Copy(repo))!, repo.Git("rev-parse", "HEAD"), There(repo));
        repo.Commit("Later", ("later.txt", "later\n"));

        Assert.Equal(HistoryPushRefusal.BranchMoved, (await _push.PushAsync(repo.Path, "feature", head, copy.Name, copy.Tip)).Refusal);
        Assert.Equal(before, There(repo));
    }

    [SkippableFact]
    public async Task AnUpstreamWithAnotherName_IsNeverPushedTo()
    {
        using var repo = Pushed();
        repo.Git("switch", "-q", "-c", "topic", "--track", "origin/main");
        repo.Commit("Topic", ("topic.txt", "topic\n"));
        repo.Git("config", "push.default", "upstream");

        Assert.Null(await _push.CopyAsync(repo.Path, "topic", repo.Git("rev-parse", "HEAD")));
    }

    [SkippableFact]
    public async Task TheRemoteThatGitPushesTo_IsUsed_AndItsMainBranchIsKnown()
    {
        using var repo = Pushed();
        repo.Git("init", "-q", "--bare", repo.Beside("fork.git"));
        repo.Git("remote", "add", "fork", repo.Beside("fork.git"));
        repo.Git("push", "-q", "fork", "feature");
        repo.Git("symbolic-ref", "refs/remotes/fork/HEAD", "refs/remotes/fork/feature");
        repo.Git("config", "branch.feature.pushRemote", "fork");
        repo.Commit("c", ("c.txt", "c\n"));

        var copy = (await Copy(repo))!;

        Assert.Equal(("fork/feature", true, 1, 0), (copy.Name, copy.IsDefault, copy.Adds, copy.Replaces));
        // Another remote than the one on screen.
        repo.Git("config", "branch.feature.pushRemote", "origin");
        Assert.Equal(HistoryPushRefusal.RemoteMoved, (await Push(repo, copy)).Refusal);
    }

    [SkippableFact]
    public async Task AHookThatRefuses_IsQuoted_AndNothingIsPushed()
    {
        using var repo = Pushed();
        var before = There(repo);
        repo.Hook("pre-push", "echo 'tests fail, see https://me:secret@example.com/x' >&2; exit 1");
        repo.Commit("c", ("c.txt", "c\n"));

        var pushed = await Push(repo, (await Copy(repo))!);

        Assert.Equal(HistoryPushRefusal.NotThere, pushed.Refusal);
        Assert.Contains("tests fail, see https://example.com/x", pushed.Message);
        Assert.Equal(before, There(repo));
    }

    [SkippableFact]
    public async Task TheRemoteTookIt_AndGitFailed_IsNotCalledNothing()
    {
        Skip.If(OperatingSystem.IsWindows(), "the hook ends its parent with kill");
        using var repo = Pushed();
        var hook = Path.Combine(repo.Beside("origin.git"), "hooks", "post-receive");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\nkill -9 $PPID\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        repo.Commit("c", ("c.txt", "c\n"));

        var pushed = await Push(repo, (await Copy(repo))!);

        Assert.Equal(repo.Git("rev-parse", "HEAD"), There(repo));
        Assert.Equal(HistoryPushRefusal.PushedWithProblem, pushed.Refusal);
    }

    /// <summary>What an https server does whose answer is lost: the commits are there, git fails and says nothing of the branch.</summary>
    [SkippableFact]
    public async Task GitSaysNothing_TheRemoteIsAsked()
    {
        using var repo = Pushed();
        repo.Commit("c", ("c.txt", "c\n"));
        // Asked by its name alone, this one would answer first.
        repo.Git("push", "-q", "origin", "HEAD~1:refs/backup/refs/heads/feature");
        var copy = (await Copy(repo))!;
        repo.Hook("pre-push", "git push -q --no-verify origin HEAD:refs/heads/feature; exit 1");

        Assert.Equal(HistoryPushRefusal.PushedWithProblem, (await Push(repo, copy)).Refusal);
        Assert.Equal(repo.Git("rev-parse", "HEAD"), There(repo));
    }

    [SkippableFact]
    public async Task TheRemoteThatSaysNo_IsQuoted()
    {
        using var repo = Pushed();
        repo.Git("--git-dir", repo.Beside("origin.git"), "config", "receive.denyNonFastForwards", "true");
        repo.Git("commit", "-q", "--amend", "-m", "b, said better");

        var pushed = await Push(repo, (await Copy(repo))!);

        Assert.Equal(HistoryPushRefusal.GitRefused, pushed.Refusal);
        Assert.Contains("[remote rejected]", pushed.Message);
    }

    [SkippableFact]
    public async Task ARemoteThatCannotBeReached_IsNotCalledNothing()
    {
        using var repo = Pushed();
        repo.Commit("c", ("c.txt", "c\n"));
        var copy = (await Copy(repo))!;
        repo.Git("remote", "set-url", "origin", repo.Beside("gone.git"));

        Assert.Equal(HistoryPushRefusal.OutcomeUnknown, (await Push(repo, copy)).Refusal);
    }

    [SkippableFact]
    public async Task TagsStayHere_WhateverTheSettingSays()
    {
        using var repo = Pushed();
        repo.Commit("c", ("c.txt", "c\n"));
        repo.Git("tag", "-a", "mine", "-m", "mine");
        repo.Git("config", "push.followTags", "true");

        Assert.Null((await Push(repo, (await Copy(repo))!)).Refusal);

        Assert.Equal("", repo.Git("--git-dir", repo.Beside("origin.git"), "tag"));
    }

    [SkippableFact]
    public async Task ARemoteWithTwoAddresses_IsNotOffered()
    {
        using var repo = Pushed();
        repo.Commit("c", ("c.txt", "c\n"));
        repo.Git("remote", "set-url", "--add", "--push", "origin", repo.Beside("origin.git"));
        repo.Git("remote", "set-url", "--add", "--push", "origin", repo.Beside("second.git"));

        Assert.Null(await Copy(repo));
    }

    [SkippableFact]
    public async Task TheMainBranch_IsKnownWithoutAClone_AndAShallowOneSaysSo()
    {
        using var repo = Pushed();
        repo.Git("switch", "-q", "main");
        repo.Commit("On main", ("m.txt", "m\n"));
        var copy = (await _push.CopyAsync(repo.Path, "main", repo.Git("rev-parse", "HEAD")))!;
        Assert.Equal((true, false), (copy.IsDefault, copy.IsShallow));

        repo.Git("switch", "-q", "feature");
        repo.Git("commit", "-q", "--amend", "-m", "b, said better");
        File.WriteAllText(Path.Combine(repo.Path, ".git", "shallow"), repo.Git("rev-parse", "main~1") + "\n");
        Assert.True((await Copy(repo))!.IsShallow);
    }

    private Task<HistoryRemoteCopy?> Copy(ScratchRepo repo) => _push.CopyAsync(repo.Path, "feature", repo.Git("rev-parse", "HEAD"));

    private Task<HistoryPushed> Push(ScratchRepo repo, HistoryRemoteCopy copy) =>
        _push.PushAsync(repo.Path, "feature", repo.Git("rev-parse", "HEAD"), copy.Name, copy.Tip);

    private static string There(ScratchRepo repo) => repo.Git("--git-dir", repo.Beside("origin.git"), "rev-parse", "refs/heads/feature");

    /// <summary>feature with commits a and b, main and feature pushed to origin.</summary>
    private static ScratchRepo Pushed()
    {
        var repo = new ScratchRepo("history-push");
        foreach (var name in new[] { "a", "b" }) repo.Commit(name, ($"{name}.txt", name + "\n"));
        repo.Git("init", "-q", "--bare", "-b", "main", repo.Beside("origin.git"));
        repo.Git("remote", "add", "origin", repo.Beside("origin.git"));
        repo.Git("push", "-q", "-u", "origin", "main", "feature");
        return repo;
    }

    /// <summary>A commit on top of the remote branch, from a clone of its own.</summary>
    private static string SomebodyPushes(ScratchRepo repo)
    {
        var clone = repo.Beside("theirs");
        repo.Git("clone", "-q", "-b", "feature", repo.Beside("origin.git"), clone);
        repo.Git("-C", clone, "-c", "user.name=Bo", "-c", "user.email=bo@example.com", "commit", "-q", "--allow-empty", "-m", "Theirs");
        repo.Git("-C", clone, "push", "-q", "origin", "feature");
        return repo.Git("-C", clone, "rev-parse", "HEAD");
    }
}
