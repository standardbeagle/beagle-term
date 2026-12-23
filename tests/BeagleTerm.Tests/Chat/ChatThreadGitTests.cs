using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>What a thread changed, read with the host's git from a real repository.</summary>
public sealed class ChatThreadGitTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("thread-git");

    public void Dispose() => _temp.Dispose();

    private async Task<string> Git(params string[] args)
    {
        List<string> all = ["-C", _temp.Path, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args];
        var r = await ProcessRunner.RunCappedAsync("git", all, CancellationToken.None,
            new ProcessRunner.Options { Timeout = TestTimeouts.Hang, NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private Task Write(string name, string text) => File.WriteAllTextAsync(Path.Combine(_temp.Path, name), text);

    private async Task<string> CommitAsync(string message)
    {
        await Git("add", "-A");
        await Git("commit", "-q", "-m", message);
        return await Git("rev-parse", "HEAD");
    }

    [Fact]
    public async Task CommittedUncommittedAndNewFiles_AllCount_AndIgnoredOnesDoNot()
    {
        await Git("init", "-q", "-b", "main");
        await Write(".gitignore", "out.log\n");
        await Write("a.txt", "one\n");
        await Write("b.txt", "one\n");
        var start = await CommitAsync("first");
        Assert.Equal(0, (await ChatThreadGit.ChangesAsync(_temp.Path, start))!.Count);
        Assert.Equal(("", false), await ChatThreadGit.DiffAsync(_temp.Path, start));

        await Write("a.txt", "committed\n");
        await CommitAsync("second");
        await Write("b.txt", "not committed\n");
        await Write("new file.txt", "brand new\n");
        await Write("out.log", "noise\n");

        var changes = (await ChatThreadGit.ChangesAsync(_temp.Path, start))!;
        Assert.Equal(["a.txt", "b.txt", "new file.txt"], changes.Names.Order(StringComparer.Ordinal));
        var (diff, truncated) = (await ChatThreadGit.DiffAsync(_temp.Path, start))!.Value;
        Assert.False(truncated);
        Assert.Contains("+committed", diff);
        Assert.Contains("+not committed", diff);
        Assert.Contains("+brand new", diff);
        Assert.DoesNotContain("noise", diff);
        // Reading leaves the new file as it was: not added.
        Assert.Contains("?? \"new file.txt\"", await Git("status", "--porcelain"));
    }

    [Fact]
    public async Task ALongChange_IsCutAtALinesEnd_AndSaysSo()
    {
        await Git("init", "-q", "-b", "main");
        await Write("a.txt", "one\n");
        var start = await CommitAsync("first");
        await Write("big.txt", string.Concat(Enumerable.Repeat("a line of text\n", 100_000)));
        var (diff, truncated) = (await ChatThreadGit.DiffAsync(_temp.Path, start))!.Value;
        Assert.True(truncated);
        Assert.InRange(diff.Length, 1, ChatThreadGit.MaxDiffChars);
        Assert.EndsWith("\n", diff);
    }

    [Fact]
    public async Task AFolderThatIsGone_OrNoCommit_IsUnknown_NotUnchanged()
    {
        Assert.Null(await ChatThreadGit.ChangesAsync(Path.Combine(_temp.Path, "gone"), "HEAD"));
        await Git("init", "-q", "-b", "main");
        Assert.Null(await ChatThreadGit.ChangesAsync(_temp.Path, "0123456789012345678901234567890123456789"));
        Assert.Null(await ChatThreadGit.DiffAsync(_temp.Path, "0123456789012345678901234567890123456789"));
    }
}
