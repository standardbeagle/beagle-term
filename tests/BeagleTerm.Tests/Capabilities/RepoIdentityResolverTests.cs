using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// B1: the daemon's repository identity, read from files alone, against repositories laid out by
/// hand in a temp directory (no <c>git</c> needed, so these run in the fast gate on every host).
/// </summary>
public sealed class RepoIdentityResolverTests : IDisposable
{
    private readonly string _root;
    private readonly TestTempDir _rootTmp = TestTempDir.Create("repoid");

    public RepoIdentityResolverTests()
    {
        _root = _rootTmp.Path;
    }

    public void Dispose()
    {
        _rootTmp.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int mkfifo([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, uint mode);

    /// <summary>A FIFO named <c>.git</c> blocked open(2) until a writer appeared, and with it the backlog's queue.</summary>
    [SkippableFact]
    public async Task AGitFileThatIsAPipe_IsNotReadAndNeverBlocks()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "mkfifo test runs on Linux");
        var folder = Path.Combine(_root, "piped");
        Directory.CreateDirectory(folder);
        Assert.Equal(0, mkfifo(Path.Combine(folder, ".git"), Convert.ToUInt32("600", 8)));

        Assert.Equal((folder, null), await Task.Run(() => RepoIdentityResolver.Locate(folder)).WaitAsync(TestTimeouts.Hang));
    }

    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>A minimal git directory: HEAD and, optionally, a config with an origin.</summary>
    private static void MakeGitDir(string gitDir, string head, string? originUrl = null)
    {
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "HEAD"), head + "\n");
        var config = "[core]\n\trepositoryformatversion = 0\n\tbare = false\n";
        if (originUrl is not null)
            config += "[remote \"upstream\"]\n\turl = https://example.com/other/thing.git\n"
                    + $"[remote \"origin\"]\n\turl = {originUrl}\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n";
        File.WriteAllText(Path.Combine(gitDir, "config"), config);
    }

    /// <summary>Where a folder really is: the temp directory itself may be named through a link.</summary>
    private static string Real(string folder) => RepoPaths.Canonicalize(RepoPaths.RealPath(folder));

    /// <summary>A shell in the folder it was sent to says the link; <c>/proc</c> and git say where it really is.</summary>
    [SkippableFact]
    public void A_repository_reached_through_a_link_is_the_same_project_as_by_its_own_name()
    {
        Skip.If(OperatingSystem.IsWindows(), "a symbolic link needs a privilege there");
        var real = Real(MakeRepo("disk/app"));
        var gitDir = Path.Combine(real, ".git", "worktrees", "wt");
        MakeGitDir(gitDir, "ref: refs/heads/task");
        File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..\n");
        var link = Path.Combine(_root, "app");
        Directory.CreateSymbolicLink(link, real);
        var deep = Directory.CreateDirectory(Path.Combine(real, "src")).FullName;
        var worktree = Directory.CreateDirectory(Path.Combine(_root, "wt")).FullName;
        // A worktree made from a shell that was in the link.
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(link, ".git", "worktrees", "wt")}\n");

        var byName = RepoIdentityResolver.Resolve(real);
        Assert.Equal("repo:" + real, byName.ProjectKey);
        Assert.Equal(byName, RepoIdentityResolver.Resolve(link));
        Assert.Equal(byName, RepoIdentityResolver.Resolve(Path.Combine(link, "src")));
        Assert.Equal(byName, RepoIdentityResolver.Resolve(deep));
        Assert.Equal(byName.ProjectKey, RepoIdentityResolver.Resolve(worktree).ProjectKey);
    }

    private string MakeRepo(string name, string head = "ref: refs/heads/main", string? originUrl = null)
    {
        var repo = Path.Combine(_root, name);
        MakeGitDir(Path.Combine(repo, ".git"), head, originUrl);
        return repo;
    }

    [Fact]
    public void Plain_repository_reports_its_root_branch_and_normalised_origin()
    {
        var repo = MakeRepo("storefront", originUrl: "https://andy:s3cret@GitHub.com/Acme/Storefront.git");

        var id = RepoIdentityResolver.Resolve(repo);

        Assert.Equal(RepoIdentityStates.Repo, id.State);
        Assert.Equal(Real(repo), id.Root);
        Assert.Equal(id.Root, id.MainRoot);
        Assert.Equal("main", id.Branch);
        Assert.False(id.IsLinkedWorktree);
        Assert.False(id.Detached);
        Assert.Equal("github.com/Acme/Storefront", id.OriginUrl);
    }

    [Fact]
    public void A_subdirectory_resolves_to_the_repository_above_it()
    {
        var repo = MakeRepo("app", head: "ref: refs/heads/feature/rail");
        var deep = Path.Combine(repo, "src", "lib", "stores");
        Directory.CreateDirectory(deep);

        var id = RepoIdentityResolver.Resolve(deep);

        Assert.Equal(RepoIdentityStates.Repo, id.State);
        Assert.Equal(Real(repo), id.Root);
        Assert.Equal("feature/rail", id.Branch);
        Assert.Null(id.OriginUrl);
    }

    [Fact]
    public void Detached_head_has_no_branch()
    {
        var repo = MakeRepo("detached", head: Sha);

        var id = RepoIdentityResolver.Resolve(repo);

        Assert.Equal(RepoIdentityStates.Repo, id.State);
        Assert.Null(id.Branch);
        Assert.True(id.Detached);
    }

    [Fact]
    public void Linked_worktree_reads_head_from_its_own_gitdir_and_config_from_the_common_one()
    {
        var main = MakeRepo("main-checkout", originUrl: "git@github.com:Acme/Repo.git");
        // What `git worktree add ../wt -b task` leaves behind.
        var wtGitDir = Path.Combine(main, ".git", "worktrees", "wt");
        Directory.CreateDirectory(wtGitDir);
        File.WriteAllText(Path.Combine(wtGitDir, "HEAD"), "ref: refs/heads/task\n");
        File.WriteAllText(Path.Combine(wtGitDir, "commondir"), "../..\n");
        var wt = Path.Combine(_root, "wt");
        Directory.CreateDirectory(wt);
        File.WriteAllText(Path.Combine(wt, ".git"), $"gitdir: {wtGitDir}\n");

        var id = RepoIdentityResolver.Resolve(Path.Combine(wt));

        Assert.Equal(RepoIdentityStates.Repo, id.State);
        Assert.True(id.IsLinkedWorktree);
        Assert.Equal(Real(wt), id.Root);
        Assert.Equal(Real(main), id.MainRoot);
        Assert.Equal("task", id.Branch);
        Assert.Equal("github.com/Acme/Repo", id.OriginUrl);
    }

    [Fact]
    public void A_relative_gitdir_is_relative_to_the_dot_git_file()
    {
        // A submodule's `.git` file: relative, and no commondir — not a linked worktree.
        var super = MakeRepo("super");
        MakeGitDir(Path.Combine(super, ".git", "modules", "lib"), "ref: refs/heads/main");
        var sub = Path.Combine(super, "lib");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, ".git"), "gitdir: ../.git/modules/lib\n");

        var id = RepoIdentityResolver.Resolve(sub);

        Assert.Equal(RepoIdentityStates.Repo, id.State);
        Assert.False(id.IsLinkedWorktree);
        Assert.Equal(Real(sub), id.Root);
        Assert.Equal(id.Root, id.MainRoot);
    }

    [Fact]
    public void No_repository_above_the_directory_is_none()
    {
        var plain = Path.Combine(_root, "not-a-repo", "deeper");
        Directory.CreateDirectory(plain);

        // The temp root itself could in principle sit inside a checkout; the assertion is only
        // meaningful when it does not.
        if (RepoIdentityResolver.Resolve(_root).State != RepoIdentityStates.None) return;

        var id = RepoIdentityResolver.Resolve(plain);

        Assert.Equal(RepoIdentityStates.None, id.State);
        Assert.Null(id.Root);
        Assert.Null(id.Branch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("HKLM:\\Software")]
    [InlineData("relative/path")]
    public void A_non_filesystem_location_is_none(string? cwd)
        => Assert.Equal(RepoIdentityStates.None, RepoIdentityResolver.Resolve(cwd).State);

    [Fact]
    public void A_missing_directory_is_none()
        => Assert.Equal(RepoIdentityStates.None,
            RepoIdentityResolver.Resolve(Path.Combine(_root, "gone")).State);

    [Theory]
    [InlineData("not a gitdir line\n")]
    [InlineData("gitdir:\n")]
    [InlineData("gitdir: /definitely/not/here/.git/worktrees/x\n")]
    public void A_malformed_dot_git_file_is_error(string contents)
    {
        var wt = Path.Combine(_root, "broken");
        Directory.CreateDirectory(wt);
        File.WriteAllText(Path.Combine(wt, ".git"), contents);

        var id = RepoIdentityResolver.Resolve(wt);

        Assert.Equal(RepoIdentityStates.Error, id.State);
        Assert.Null(id.Root);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("ref:")]
    public void An_unreadable_head_is_error(string head)
    {
        var repo = Path.Combine(_root, "badhead");
        MakeGitDir(Path.Combine(repo, ".git"), head);
        Assert.Equal(RepoIdentityStates.Error, RepoIdentityResolver.Resolve(repo).State);
    }

    [Fact]
    public void Config_parsing_takes_origin_only_and_handles_quotes_comments_and_case()
    {
        const string config = "[Remote \"upstream\"]\n  url = https://a/b\n"
                            + "[remote \"origin\"] ; trailing comment\n"
                            + "  URL = \"git@Host.Example:team/proj.git\" # comment\n"
                            + "  url = https://second/one\n";
        Assert.Equal("git@Host.Example:team/proj.git", RepoIdentityResolver.ReadOriginUrl(config));
        Assert.Null(RepoIdentityResolver.ReadOriginUrl("[remote \"Origin\"]\n url = x\n"));
    }

    // ---- URL normalisation ----

    [Theory]
    [InlineData("https://user:token@GitHub.com/Acme/Repo.git", "github.com/Acme/Repo")]
    [InlineData("https://x-access-token:ghp_abc@github.com/Acme/Repo", "github.com/Acme/Repo")]
    [InlineData("git@github.com:Acme/Repo.git", "github.com/Acme/Repo")]
    [InlineData("ssh://git@host:22/owner/repo.git", "host/owner/repo")]
    [InlineData("ssh://git@Host.Example:2222/owner/repo.git", "host.example:2222/owner/repo")]
    [InlineData("https://github.com:443/Acme/Repo/", "github.com/Acme/Repo")]
    [InlineData("http://gitlab.local/group/sub/proj.git?x=1#frag", "gitlab.local/group/sub/proj")]
    [InlineData("git://example.org/r.git", "example.org/r")]
    [InlineData("ssh://git@[::1]:22/r.git", "[::1]/r")]
    [InlineData("  git@github.com:Acme/Repo.git  ", "github.com/Acme/Repo")]
    public void Remote_urls_normalise_to_one_form(string url, string expected)
        => Assert.Equal(expected, RepoUrlNormalizer.Normalize(url));

    [Fact]
    public void The_forms_of_one_repository_compare_equal()
    {
        var forms = new[]
        {
            "https://user:pw@github.com/Acme/Repo.git",
            "git@GITHUB.COM:Acme/Repo.git",
            "ssh://git@github.com/Acme/Repo",
            "ssh://git@github.com:22/Acme/Repo.git/",
        };
        Assert.Single(forms.Select(RepoUrlNormalizer.Normalize).Distinct());
    }

    [Theory]
    [InlineData("/srv/git/repo.git", "/srv/git/repo")]
    [InlineData("file:///srv/git/repo.git", "/srv/git/repo")]
    [InlineData(@"C:\Repos\Thing.git", @"C:\Repos\Thing")]
    [InlineData("file:///c:/Repos/Thing.git", @"C:\Repos\Thing")]
    [InlineData(@"\\server\share\repo.git", @"\\server\share\repo")]
    public void Local_remotes_normalise_to_canonical_paths(string url, string expected)
        => Assert.Equal(expected, RepoUrlNormalizer.Normalize(url));

    // ---- path canonicalisation ----

    [Theory]
    [InlineData("/home/u/work/", "/home/u/work")]
    [InlineData("/home//u/./work/../src", "/home/u/src")]
    [InlineData("/", "/")]
    [InlineData(@"c:\Users\U\work\", @"C:\Users\U\work")]
    [InlineData("C:/Users/U/work", @"C:\Users\U\work")]
    [InlineData(@"C:\Users\U\.\work\..\src", @"C:\Users\U\src")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData("c:", @"C:\")]
    [InlineData(@"\\server\share\dir\", @"\\server\share\dir")]
    [InlineData(@"Microsoft.PowerShell.Core\FileSystem::C:\work", @"C:\work")]
    public void Paths_canonicalise_for_both_hosts(string path, string expected)
        => Assert.Equal(expected, RepoPaths.Canonicalize(path));

    // ---- the cache ----

    [Fact]
    public void ARepositoryReadWhileGitWasStillWritingIt_IsReadAgain()
    {
        // `git init` stands in the folder it makes: a look at that program's place finds a .git with no HEAD yet.
        var repo = Path.Combine(_root, "half-written");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var cache = new RepoIdentityCache();
        Assert.Equal(RepoIdentityStates.Error, cache.Get(repo).State);

        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");

        Assert.Equal(RepoIdentityStates.Repo, cache.Get(repo).State);
    }

    [Fact]
    public void Cache_rereads_after_its_ttl_and_on_refresh_only()
    {
        var clock = new FakeTimeProvider();
        var reads = 0;
        var cache = new RepoIdentityCache(clock, _ => { reads++; return RepoIdentity.NoRepo; });

        cache.Get("/w");
        cache.Get("/w");
        Assert.Equal(1, reads);

        cache.Get("/w", refresh: true);
        Assert.Equal(2, reads);

        clock.Advance(RepoIdentityCache.Ttl - TimeSpan.FromSeconds(1));
        cache.Get("/w");
        Assert.Equal(2, reads);

        clock.Advance(TimeSpan.FromSeconds(2));
        cache.Get("/w");
        Assert.Equal(3, reads);

        cache.Get("/other");
        Assert.Equal(4, reads);
    }

    /// <summary>A cache over the disk that counts what it reads there, on a clock an hour ahead: the files written by the test are old to it.</summary>
    private static (RepoIdentityCache Cache, FakeTimeProvider Clock, Func<int> Reads) Counted(TimeSpan? ahead = null)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow + (ahead ?? TimeSpan.FromHours(1)));
        var reads = 0;
        return (new RepoIdentityCache(clock) { Observed = (_, _) => reads++ }, clock, () => reads);
    }

    [Fact]
    public void What_is_current_is_read_again_only_after_a_change_and_after_the_ttl()
    {
        var repo = Path.Combine(_root, "kept");
        MakeGitDir(Path.Combine(repo, ".git"), "ref: refs/heads/main", "https://github.com/acme/one.git");
        var (cache, clock, reads) = Counted();
        for (var i = 0; i < 3; i++) Assert.Equal("main", cache.GetCurrent(repo).Branch);
        Assert.Equal(1, reads());

        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/topic\n");
        Assert.Equal("topic", cache.GetCurrent(repo).Branch);
        MakeGitDir(Path.Combine(repo, ".git"), "ref: refs/heads/topic", "https://github.com/acme/another.git");
        Assert.Equal("github.com/acme/another", cache.GetCurrent(repo).OriginUrl);
        Assert.Equal(3, reads());

        // What else git writes there says nothing about it.
        File.WriteAllText(Path.Combine(repo, ".git", "index"), "x");
        cache.GetCurrent(repo);
        Assert.Equal(3, reads());
        clock.Advance(RepoIdentityCache.Ttl);
        cache.GetCurrent(repo);
        Assert.Equal(4, reads());
    }

    [Fact]
    public void What_is_current_knows_a_folder_that_was_made_a_repository_moved_or_deleted()
    {
        var outer = Path.Combine(_root, "outer");
        var deep = Path.Combine(outer, "a", "b");
        Directory.CreateDirectory(deep);
        var (cache, _, _) = Counted();
        Assert.Equal(RepoIdentityStates.None, cache.GetCurrent(deep).State);
        MakeGitDir(Path.Combine(outer, ".git"), "ref: refs/heads/outer");
        Assert.Equal("outer", cache.GetCurrent(deep).Branch);
        // Nearer than the one it is in.
        MakeGitDir(Path.Combine(outer, "a", ".git"), "ref: refs/heads/inner");
        Assert.Equal("inner", cache.GetCurrent(deep).Branch);
        Directory.Move(Path.Combine(outer, "a", ".git"), Path.Combine(outer, "a", "git-away"));
        Assert.Equal("outer", cache.GetCurrent(deep).Branch);

        Directory.Move(outer, outer + "-moved");
        Assert.Equal(RepoIdentityStates.None, cache.GetCurrent(deep).State);
        Directory.Move(outer + "-moved", outer);
        Assert.Equal("outer", cache.GetCurrent(deep).Branch);
        Directory.Delete(outer, recursive: true);
        Assert.Equal(RepoIdentityStates.None, cache.GetCurrent(deep).State);
    }

    [Fact]
    public void What_is_current_of_a_linked_worktree_follows_its_own_head_and_its_git_file()
    {
        var common = Path.Combine(_root, "main", ".git");
        MakeGitDir(common, "ref: refs/heads/main");
        var tree = Path.Combine(_root, "tree");
        Directory.CreateDirectory(tree);
        foreach (var name in new[] { "one", "other" })
        {
            var own = Path.Combine(common, "worktrees", name);
            Directory.CreateDirectory(own);
            File.WriteAllText(Path.Combine(own, "HEAD"), $"ref: refs/heads/{name}\n");
            File.WriteAllText(Path.Combine(own, "commondir"), "../..\n");
        }
        void PointTo(string name) => File.WriteAllText(Path.Combine(tree, ".git"), $"gitdir: {Path.Combine(common, "worktrees", name)}\n");
        PointTo("one");
        var (cache, _, reads) = Counted();
        Assert.Equal("one", cache.GetCurrent(tree).Branch);
        File.WriteAllText(Path.Combine(common, "HEAD"), "ref: refs/heads/elsewhere\n");
        Assert.Equal(("one", 1), (cache.GetCurrent(tree).Branch, reads()));
        File.WriteAllText(Path.Combine(common, "worktrees", "one", "HEAD"), "ref: refs/heads/next\n");
        Assert.Equal("next", cache.GetCurrent(tree).Branch);
        PointTo("other");
        Assert.Equal("other", cache.GetCurrent(tree).Branch);
    }

    [Fact]
    public void What_was_written_just_now_is_not_taken_for_unchanged()
    {
        // A second write can have the time and the length of the first.
        var repo = Path.Combine(_root, "young");
        MakeGitDir(Path.Combine(repo, ".git"), "ref: refs/heads/one");
        var head = Path.Combine(repo, ".git", "HEAD");
        var at = File.GetLastWriteTimeUtc(head);
        var (cache, _, _) = Counted(TimeSpan.Zero);
        Assert.Equal("one", cache.GetCurrent(repo).Branch);
        File.WriteAllText(head, "ref: refs/heads/two\n");
        File.SetLastWriteTimeUtc(head, at);
        Assert.Equal("two", cache.GetCurrent(repo).Branch);
    }

    [Theory]
    [InlineData("git checkout -b x", true)]
    [InlineData("  git", true)]
    [InlineData("GIT status", true)]
    [InlineData("& git.exe pull", true)]
    [InlineData("& 'C:\\Program Files\\Git\\cmd\\git.exe' fetch", true)]
    [InlineData("/usr/bin/git switch main", true)]
    [InlineData("git;ls", true)]
    [InlineData("gitk", false)]
    [InlineData("ls git", false)]
    [InlineData("echo git", false)]
    [InlineData("", false)]
    public void A_git_command_is_recognised_by_its_first_word(string command, bool expected)
        => Assert.Equal(expected, RepoIdentityCache.IsGitCommand(command));
}
