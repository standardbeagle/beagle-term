using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Projects;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Projects;

/// <summary>
/// Which projects the daemon offers in lists, and which leave its registry by themselves (<see cref="ProjectOffer"/>), against
/// real folders. The temp directory and the home directory are folders of the test's own.
/// </summary>
public sealed class ProjectOfferTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("project-offer");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly string _tmp;
    private readonly string _home;
    private string? _mounts;
    private string? _fstab;

    public ProjectOfferTests()
    {
        // As the registry spells them, so a temp directory reached through a link compares equal.
        _tmp = ProjectRegistry.NormalizeFolder(Directory.CreateDirectory(Path.Combine(_temp.Path, "tmp")).FullName)!;
        _home = ProjectRegistry.NormalizeFolder(Directory.CreateDirectory(Path.Combine(_temp.Path, "home")).FullName)!;
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>When the repositories in the folders were made; null: that can't be told.</summary>
    private DateTime? _repositoryMade = DateTime.UnixEpoch;

    private ProjectRegistry NewRegistry(string? db = null, params OfferReason[] reasons) => NewRegistry(db, ProjectRegistry.MaxProjects, reasons);

    private ProjectRegistry NewRegistry(int max, params OfferReason[] reasons) => NewRegistry(null, max, reasons);

    private ProjectRegistry NewRegistry(string? db, int max, OfferReason[] reasons)
    {
        var offer = new ProjectOffer(new FolderPlaces([_tmp], _home, () => _mounts, () => _fstab), _ => _repositoryMade);
        offer.Reasons.AddRange(reasons);
        return new ProjectRegistry(db, _time, max, _home, offer);
    }

    private string Folder(string parent, string name) =>
        ProjectRegistry.NormalizeFolder(Directory.CreateDirectory(Path.Combine(parent, name)).FullName)!;

    private static string Open(ProjectRegistry reg, string folder, bool opened = true) =>
        reg.Record(folder, new RepoIdentity(RepoIdentityStates.Repo, folder, folder, "main", false, null), opened)!;

    private void After(TimeSpan time, ProjectRegistry reg)
    {
        _time.Advance(time);
        reg.Review();
    }

    [Fact]
    public void Real_projects_are_offered_and_temporary_missing_and_agent_folders_are_not()
    {
        var reg = NewRegistry();
        var real = Open(reg, Folder(_home, "work/app"));
        var temp = Open(reg, Folder(_tmp, "pytest-1"));
        var agent = Open(reg, Folder(_home, ".cache/agent-work/app"));
        var scratch = Open(reg, Folder(_home, "work/scratch/app"));
        var goneFolder = Folder(_home, "work/gone");
        var gone = Open(reg, goneFolder);
        Directory.Delete(goneFolder);

        reg.Review();

        Assert.Equal([real], reg.ListOffered().Select(e => e.Key));
        Assert.All(new[] { temp, agent, scratch, gone }, k => Assert.False(reg.IsOffered(k), k));
        Assert.Equal(5, reg.List().Count);
    }

    [Fact]
    public void A_temp_folder_is_recorded_only_when_something_is_opened_there_and_the_temp_directory_never()
    {
        var reg = NewRegistry();
        var folder = Folder(_tmp, "clone");

        Assert.Null(reg.Record(folder, new RepoIdentity(RepoIdentityStates.Repo, folder, folder, "main", false, null), opened: false));
        Assert.Null(reg.Record(_tmp, new RepoIdentity(RepoIdentityStates.Repo, _tmp, _tmp, "main", false, null), opened: true));
        Assert.Empty(reg.List());

        Assert.True(reg.IsOffered(Open(reg, folder)));
        Assert.Single(reg.List());
    }

    [Fact]
    public void A_temporary_project_leaves_a_day_after_its_last_use_and_a_missing_one_after_a_week()
    {
        var reg = NewRegistry();
        List<(string Key, string Why)> removed = [];
        reg.Removed += (key, why) => removed.Add((key, why));
        var real = Open(reg, Folder(_home, "work/app"));
        var agent = Open(reg, Folder(_home, ".cache/x/app"));
        var temp = Open(reg, Folder(_tmp, "clone"));
        var goneFolder = Folder(_home, "work/gone");
        var gone = Open(reg, goneFolder);
        Directory.Delete(goneFolder);

        After(ProjectOffer.TemporaryKeep - TimeSpan.FromMinutes(1), reg);
        Assert.Empty(removed);
        After(TimeSpan.FromMinutes(1), reg);
        Assert.Equal([(temp, "retired")], removed);
        After(ProjectOffer.MissingKeep, reg);
        Assert.Equal([(temp, "retired"), (gone, "retired")], removed);
        After(TimeSpan.FromDays(365), reg);
        Assert.Equal(new[] { agent, real }.Order(), reg.List().Select(e => e.Key).Order());
    }

    [Fact]
    public void What_is_pinned_or_held_is_offered_and_never_leaves()
    {
        HashSet<string> notices = [];
        var running = new List<string>();
        var reg = NewRegistry(null, new OfferReason("notices", Keys: () => notices), new OfferReason("terminals", Folders: () => running));
        var pinned = Open(reg, Folder(_tmp, "pinned"));
        reg.SetPinned(pinned, true);
        var noticed = Open(reg, Folder(_tmp, "noticed"));
        notices.Add(noticed);
        var busyFolder = Folder(_tmp, "busy");
        var busy = Open(reg, busyFolder);
        running.Add(Folder(busyFolder, "src"));

        After(TimeSpan.FromDays(400), reg);
        Assert.Equal(new[] { busy, noticed, pinned }.Order(), reg.ListOffered().Select(e => e.Key).Order());

        // What held it is over: it goes by the rule again.
        running.Clear();
        After(TimeSpan.FromMinutes(1), reg);
        Assert.Equal(new[] { noticed, pinned }.Order(), reg.List().Select(e => e.Key).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nothing_leaves_while_a_reason_cannot_answer(bool throws)
    {
        var broken = true;
        var reg = NewRegistry(null, new OfferReason("notices", Keys: () => !broken ? [] : throws ? throw new IOException("locked") : null));
        Open(reg, Folder(_tmp, "clone"));

        After(TimeSpan.FromDays(30), reg);
        Assert.Single(reg.List());

        broken = false;
        reg.Review();
        Assert.Empty(reg.List());
    }

    [Fact]
    public void Nothing_leaves_in_the_first_minutes_after_a_start_and_what_was_not_offered_still_is_not()
    {
        var db = Path.Combine(_temp.Path, "data", "projects.db");
        var folder = Folder(_tmp, "clone");
        var key = Open(NewRegistry(db), folder);
        _time.Advance(TimeSpan.FromDays(30));

        var reg = NewRegistry(db);
        Assert.False(reg.IsOffered(key));
        reg.Review();
        Assert.Single(reg.List());
        After(ProjectRegistry.SettleTime, reg);
        Assert.Empty(reg.List());
    }

    [Theory]
    [InlineData(1)]     // at the cap: the registry makes room
    [InlineData(500)]   // its time is up: the review retires it
    public void Work_filed_under_a_project_while_what_holds_it_is_being_read_keeps_it(int max)
    {
        ProjectRegistry? reg = null;
        string? key = null;
        var asked = 0;
        // The answer is "nothing"; right after that work starts there.
        reg = NewRegistry(max, new OfferReason("backlog", Keys: () =>
        {
            asked++;
            if (key is not null)
            {
                reg!.UseAt(Path.Combine(_tmp, "clone", "src"));
                _time.Advance(TimeSpan.FromHours(1)); // the computer slept before the removal went on
            }
            return [];
        }));
        key = Open(reg, Folder(_tmp, "clone"));
        _time.Advance(TimeSpan.FromDays(30));

        if (max == 1) Open(reg, Folder(_home, "work/app"));
        else reg.Review();

        Assert.Equal(1, asked);
        Assert.NotNull(reg.Get(key));
        Assert.Null(reg.Use("repo:/w/never-seen"));
    }

    [Fact]
    public void Over_the_cap_nothing_goes_while_a_reason_cannot_answer_nor_what_was_just_opened()
    {
        var broken = true;
        var reg = NewRegistry(1, new OfferReason("backlog", Keys: () => broken ? null : []));
        var first = Open(reg, Folder(_home, "work/a"));
        _time.Advance(TimeSpan.FromDays(1));
        var second = Open(reg, Folder(_home, "work/b"));
        Assert.Equal(2, reg.List().Count);

        broken = false;
        var third = Open(reg, Folder(_home, "work/c"));

        Assert.Equal(new[] { second, third }.Order(), reg.List().Select(e => e.Key).Order());
        Assert.Null(reg.Get(first));
    }

    [Fact]
    public void A_folder_on_a_drive_that_is_not_there_now_is_unknown_and_stays()
    {
        if (OperatingSystem.IsWindows()) return; // mount tables are Linux's; Windows drives go by DriveInfo
        var drive = Folder(_temp.Path, "drive");
        var share = Folder(_temp.Path, "share");
        _fstab = $"UUID=1 {drive} ext4 defaults 0 2\n";
        _mounts = $"server:/x {share} nfs4 rw 0 0\n";
        var reg = NewRegistry();
        var offline = Open(reg, Path.Combine(drive, "app"));
        var remote = Open(reg, Path.Combine(share, "app"));

        After(TimeSpan.FromDays(400), reg);

        Assert.Equal(new[] { offline, remote }.Order(), reg.ListOffered().Select(e => e.Key).Order());
    }

    [Fact]
    public void A_project_is_offered_when_any_one_of_its_checkouts_is_real()
    {
        var reg = NewRegistry();
        const string origin = "github.com/acme/app";
        string At(string folder) => reg.Record(folder, new RepoIdentity(RepoIdentityStates.Repo, folder, folder, "main", false, origin), opened: true)!;
        var key = At(Folder(_tmp, "clone"));
        reg.Review();
        Assert.False(reg.IsOffered(key));

        Assert.Equal(key, At(Folder(_home, "work/app")));
        reg.Review();
        Assert.True(reg.IsOffered(key));
    }

    [Fact]
    public void Opening_a_project_again_offers_it_at_once_and_says_so()
    {
        var reg = NewRegistry();
        var folder = Folder(_tmp, "clone");
        var key = Open(reg, folder);
        reg.Review();
        Assert.False(reg.IsOffered(key));
        List<string> changed = [];
        reg.Changed += e => changed.Add(e.Key);

        Open(reg, folder);

        Assert.True(reg.IsOffered(key));
        Assert.Equal([key], changed);
    }

    private const string AppOrigin = "github.com/acme/app";

    private static string OpenCloned(ProjectRegistry reg, string folder, string origin = AppOrigin, string? main = null) =>
        reg.Record(folder, new RepoIdentity(RepoIdentityStates.Repo, folder, main ?? folder, "main", main is not null, origin), opened: true)!;

    [Fact]
    public void What_is_filed_under_an_old_key_moves_to_the_new_one_and_a_failed_move_is_tried_again()
    {
        HashSet<string> filed = [];
        List<ProjectMove> moves = [];
        var (broken, unreadable) = (true, true);
        var reg = NewRegistry(null,
            new OfferReason("notices", Keys: () => unreadable ? null : []),
            new OfferReason("backlog", Keys: () => filed, Move: m =>
            {
                if (broken) throw new IOException("disk full");
                moves.Add(m);
                if (filed.Remove(m.From)) filed.Add(m.To);
            }));
        var folder = Folder(_home, "work/app");
        var old = OpenCloned(reg, folder);
        filed.Add(old);
        _time.Advance(ProjectRegistry.TouchInterval);
        var renamed = OpenCloned(reg, folder, RenamedOrigin);

        _time.Advance(ProjectOffer.MoveAfter);

        // What can't all be read is not moved at all; what can't be moved stays listed where it is.
        reg.Review();
        Assert.True(reg.IsOffered(old));
        (broken, unreadable) = (false, true);
        reg.Review();
        Assert.Empty(moves);
        (broken, unreadable) = (true, false);
        reg.Review();
        Assert.True(reg.IsOffered(old));

        broken = false;
        reg.Review();
        Assert.Equal([new ProjectMove(old, renamed, "app-public")], moves);
        Assert.Equal([renamed], filed);
        Assert.Equal([renamed], reg.ListOffered().Select(e => e.Key));
    }

    [Fact]
    public void A_remote_that_is_switched_for_a_moment_moves_nothing()
    {
        List<ProjectMove> moves = [];
        HashSet<string> filed = [];
        var reg = NewRegistry(null, new OfferReason("backlog", Keys: () => filed, Move: moves.Add));
        var folder = Folder(_home, "work/app");
        var old = OpenCloned(reg, folder);
        filed.Add(old);
        _time.Advance(ProjectRegistry.TouchInterval);
        OpenCloned(reg, folder, RenamedOrigin);
        After(ProjectOffer.MoveAfter - ProjectRegistry.TouchInterval * 2, reg);
        Assert.Empty(moves);
        Assert.True(reg.IsOffered(old));

        OpenCloned(reg, folder);
        After(ProjectOffer.MoveAfter * 2, reg);
        Assert.DoesNotContain(moves, m => m.From == old);
    }

    [Fact]
    public void Another_repository_in_the_folder_of_an_old_one_takes_nothing_of_it()
    {
        List<ProjectMove> moves = [];
        HashSet<string> filed = [];
        var reg = NewRegistry(null, new OfferReason("backlog", Keys: () => filed, Move: moves.Add));
        var folder = Folder(_home, "work/app");
        var old = OpenCloned(reg, folder);
        filed.Add(old);
        _time.Advance(ProjectRegistry.TouchInterval);
        _repositoryMade = _time.GetUtcNow().UtcDateTime;
        var other = OpenCloned(reg, folder, RenamedOrigin);

        After(ProjectOffer.MoveAfter, reg);
        Assert.Empty(moves);
        Assert.Equal(new[] { old, other }.Order(), reg.ListOffered().Select(e => e.Key).Order());

        _repositoryMade = null;
        reg.Review();
        Assert.Empty(moves);
        _repositoryMade = DateTime.UnixEpoch;
        reg.Review();
        Assert.Equal([new ProjectMove(old, other, "app-public")], moves);
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("")] // a bare repository that has working trees
    public void A_repository_is_as_old_as_the_oldest_thing_in_it_whatever_was_written_since(string at)
    {
        var tree = Folder(_home, "work/app");
        Assert.Null(ProjectOffer.RepositoryMade(tree));
        var git = Path.Combine(tree, at);
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        var made = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        foreach (var file in new[] { "HEAD", "description", "config" }) File.WriteAllText(Path.Combine(git, file), "x");
        File.SetLastWriteTimeUtc(Path.Combine(git, "description"), made);

        Assert.Equal(made, ProjectOffer.RepositoryMade(tree));
    }

    [Fact]
    public void A_folder_that_is_gone_does_not_keep_the_old_key_of_the_one_that_is_there()
    {
        var reg = NewRegistry();
        var (gone, folder) = (Folder(_home, "old/app"), Folder(_home, "work/app"));
        OpenCloned(reg, gone);
        OpenCloned(reg, folder);
        Directory.Delete(gone);
        _time.Advance(ProjectRegistry.TouchInterval);
        var renamed = OpenCloned(reg, folder, RenamedOrigin);

        reg.Review();

        Assert.Equal([renamed], reg.ListOffered().Select(e => e.Key));
        Assert.Equal(renamed, reg.Find("app").Entry?.Key);
    }

    private const string RenamedOrigin = "github.com/acme/app-public";

    [Fact]
    public void A_repository_whose_origin_changes_is_offered_once_under_what_its_remote_says_now()
    {
        var reg = NewRegistry();
        var folder = Folder(_home, "work/app");
        var worktree = Folder(_home, "work/app-topic");
        var old = OpenCloned(reg, folder);
        OpenCloned(reg, worktree, main: folder);
        // An agent's throwaway clone under the old origin says nothing about the project.
        OpenCloned(reg, Folder(_home, ".cache/agent-work/app"));
        _time.Advance(ProjectRegistry.TouchInterval);
        var renamed = OpenCloned(reg, folder, RenamedOrigin);

        reg.Review();

        Assert.Equal([renamed], reg.ListOffered().Select(e => e.Key));
        Assert.Equal(renamed, reg.Find(folder).Entry?.Key);
        Assert.Equal(renamed, reg.Find(worktree).Entry?.Key);
        Assert.Equal(renamed, reg.Find("app").Entry?.Key);
        Assert.Equal(renamed, reg.Find("app-public").Entry?.Key);

        // The remote goes back: so does the project.
        _time.Advance(ProjectRegistry.TouchInterval);
        OpenCloned(reg, folder);
        reg.Review();
        Assert.Equal([old], reg.ListOffered().Select(e => e.Key));
    }

    [Fact]
    public void An_origin_with_another_folder_of_its_own_stays_a_project_beside_the_one_that_took_the_first()
    {
        var reg = NewRegistry();
        var (first, second) = (Folder(_home, "work/app"), Folder(_home, "work/app-2"));
        var old = OpenCloned(reg, first);
        OpenCloned(reg, second);
        _time.Advance(ProjectRegistry.TouchInterval);
        var renamed = OpenCloned(reg, first, RenamedOrigin);

        reg.Review();

        Assert.Equal(new[] { old, renamed }.Order(), reg.ListOffered().Select(e => e.Key).Order());
        Assert.Equal(renamed, reg.Find(first).Entry?.Key);
        Assert.Equal(old, reg.Find(second).Entry?.Key);
    }

    [Fact]
    public void A_folder_an_agent_program_makes_beside_its_own_is_its_work_and_one_that_only_looks_like_it_is_not()
    {
        var places = new FolderPlaces([_tmp], _home);
        Assert.All(new[] { ".claude-empty-VyTdYR/shell", ".claude-empty-VyTdYR", ".codex-work/app" },
            f => Assert.Equal(FolderPlace.AgentWork, places.ByPath(Path.Combine(_home, f))));
        Assert.All(new[] { "claude-empty-app/shell", ".claudette/shell", "work/.claude-empty-app/shell", ".dotfiles-mine", ".local-app/x" },
            f => Assert.Equal(FolderPlace.Real, places.ByPath(Path.Combine(_home, f))));
    }

    private const string TaskId = "01mb5jzjvt7qvck859vfx1zgny";

    [Fact]
    public void A_tools_copies_are_its_work_wherever_they_are_and_a_folder_with_a_similar_name_is_not()
    {
        var places = new FolderPlaces([_tmp], _home);
        Assert.All(new[] { "/mnt/c/Users/dev/.tman", "/mnt/c/Users/dev/.tman/jobs/1/app", "/work/app/.tman/x", @"C:\Users\dev\.tman\x",
                $"/work/app.tasks/{TaskId}", $"/work/app.tasks/{TaskId}/src", Path.Combine(_home, "work", "app.tasks", TaskId) },
            f => Assert.Equal(FolderPlace.AgentWork, places.ByPath(f)));
        Assert.All(new[] { "/work/.tman-notes", "/work/tman", "/work/my.tasks", "/work/my.tasks/app", $"/work/.tasks/{TaskId}", $"/work/{TaskId}" },
            f => Assert.Equal(FolderPlace.Real, places.ByPath(f)));
    }

    [Fact]
    public void Runs_list_a_real_or_pinned_project_and_no_throwaway_copy()
    {
        var reg = NewRegistry();
        bool Listed(string root, string? main = null, bool record = true)
        {
            var repo = new RepoIdentity(RepoIdentityStates.Repo, root, main ?? root, null, main is not null, null);
            var key = record ? reg.Record(root, repo, opened: true) : null;
            return reg.Offer!.ListedByRuns(key is null ? null : reg.Get(key), repo, root);
        }

        // Known to the registry or not, the answer is the same.
        foreach (var record in new[] { true, false })
        {
            Assert.True(Listed(Path.Combine(_home, "work/app"), record: record));
            Assert.False(Listed(Path.Combine(_tmp, "clone"), record: record));
            Assert.False(Listed(Path.Combine(_home, "work/scratch/app/gate"), Path.Combine(_home, "work/scratch/app/.shared.git"), record));
            Assert.False(Listed(Path.Combine(_home, "work/app/.tman/gate"), Path.Combine(_home, "work/app/.tman/.shared.git"), record));
            // A task's copy of a repository that is a real folder is that project.
            Assert.True(Listed(Path.Combine(_home, "work/lib.tasks", TaskId), Path.Combine(_home, "work/lib"), record));
        }

        // The copy of a task that has ended is no repository any more, only a folder.
        var ended = Path.Combine(_home, "work/lib.tasks", TaskId);
        var folder = reg.Record(ended, RepoIdentity.NoRepo, opened: true)!;
        Assert.False(reg.Offer!.ListedByRuns(reg.Get(folder), RepoIdentity.NoRepo, ended));
        Assert.True(reg.SetPinned(folder, true) is not null);
        Assert.True(reg.Offer!.ListedByRuns(reg.Get(folder), RepoIdentity.NoRepo, ended));
    }

    [Fact]
    public void A_repository_that_gains_an_origin_is_offered_once_and_what_is_filed_under_the_old_key_stays_listed()
    {
        var db = Path.Combine(_temp.Path, "data", "projects.db");
        HashSet<string> filed = [];
        var running = new List<string>();
        OfferReason[] reasons = [new("backlog", Keys: () => filed), new("terminals", Folders: () => running)];
        var reg = NewRegistry(db, reasons);
        var folder = Folder(_home, "work/app");
        var old = Open(reg, folder);
        _time.Advance(ProjectRegistry.TouchInterval);
        var cloned = OpenCloned(reg, folder);
        running.Add(folder);

        reg.Review();
        Assert.Equal([cloned], reg.ListOffered().Select(e => e.Key));
        Assert.Equal(cloned, reg.Find("app").Entry?.Key);
        Assert.Equal(cloned, reg.Find(folder).Entry?.Key);
        Assert.Equal(old, reg.Find(old).Entry?.Key);
        // And so after a restart, before the first review.
        Assert.False(NewRegistry(db, reasons).IsOffered(old));

        filed.Add(old);
        reg.Review();
        Assert.True(reg.IsOffered(old));
        // Both listed, so the name means either; the path is where new work goes.
        Assert.Equal(2, reg.Find("app").Ambiguous.Count);
        Assert.Equal(cloned, reg.Find(folder).Entry?.Key);
        filed.Clear();
        // The user pinned the project, not its key.
        reg.SetPinned(old, true);
        reg.Review();
        Assert.True(reg.IsOffered(old));
        After(ProjectOffer.MoveAfter, reg);
        Assert.False(reg.IsOffered(old));
        Assert.Equal((false, true), (reg.Get(old)!.Pinned, reg.Get(cloned)!.Pinned));

        After(TimeSpan.FromDays(400), reg);
        Assert.False(reg.IsOffered(old));
        Assert.NotNull(reg.Get(old));
    }

    /// <summary>Recorded before links were followed: the project goes on under its real folder's key, with its pin and what is filed.</summary>
    [SkippableFact]
    public void A_project_recorded_through_a_link_is_offered_once_and_keeps_its_pin_and_what_is_filed()
    {
        Skip.If(OperatingSystem.IsWindows(), "a symbolic link needs a privilege there");
        var db = Path.Combine(_temp.Path, "data", "projects.db");
        HashSet<string> filed = [];
        List<string> running = [];
        OfferReason[] reasons = [new("backlog", Keys: () => filed, Move: m => { if (filed.Remove(m.From)) filed.Add(m.To); }), new("terminals", Folders: () => running)];
        var reg = NewRegistry(db, reasons);
        var real = ProjectRegistry.NormalizeFolder(RepoPaths.RealPath(Folder(_home, "disk/app")))!;
        var link = Path.Combine(_home, "app");
        Directory.CreateSymbolicLink(link, real);
        var old = Open(reg, link);
        reg.SetPinned(old, true);
        filed.Add(old);
        After(TimeSpan.FromDays(1), reg);
        Assert.True(reg.IsOffered(old)); // nothing has opened it since: it stays as it is

        reg = NewRegistry(db, reasons);
        var now = Open(reg, real);
        Assert.NotEqual(old, now);
        After(ProjectOffer.MoveAfter, reg);

        Assert.Equal([now], reg.ListOffered().Select(e => e.Key));
        Assert.Equal((false, true), (reg.Get(old)!.Pinned, reg.Get(now)!.Pinned));
        Assert.Equal([now], filed);
    }

    /// <summary>With an origin the key stays, so the checkout itself takes its real name.</summary>
    [SkippableFact]
    public void A_checkout_recorded_through_a_link_is_one_checkout_with_its_real_name()
    {
        Skip.If(OperatingSystem.IsWindows(), "a symbolic link needs a privilege there");
        var reg = NewRegistry();
        var real = ProjectRegistry.NormalizeFolder(RepoPaths.RealPath(Folder(_home, "disk/app")))!;
        var link = Path.Combine(_home, "app");
        Directory.CreateSymbolicLink(link, real);
        var key = OpenCloned(reg, link);
        reg.Review();

        Assert.Equal(key, OpenCloned(reg, real));
        Assert.Equal([real], reg.Get(key)!.Checkouts.Select(c => c.Root));
    }

    /// <summary>A shell says the folder it is in as it was typed; what runs there holds the project all the same.</summary>
    [SkippableFact]
    public void A_terminal_in_a_folder_named_through_a_link_holds_the_project_there()
    {
        Skip.If(OperatingSystem.IsWindows(), "a symbolic link needs a privilege there");
        List<string> running = [];
        var reg = NewRegistry(reasons: new OfferReason("terminals", Folders: () => running));
        var real = ProjectRegistry.NormalizeFolder(RepoPaths.RealPath(Folder(_tmp, "clone")))!;
        var link = Path.Combine(_home, "clone");
        Directory.CreateSymbolicLink(link, real);
        var key = Open(reg, real);
        running.Add(link);

        After(ProjectOffer.TemporaryKeep * 2, reg);
        Assert.Equal([key], reg.ListOffered().Select(e => e.Key));
        running.Clear();
        After(ProjectOffer.TemporaryKeep, reg);
        Assert.Empty(reg.List());
    }

    /// <summary>A repository is recorded by where it really is, and the temp directory may be named through a link (a CI runner's).</summary>
    [SkippableFact]
    public void A_temp_or_home_directory_named_through_a_link_is_known_by_its_real_name_too()
    {
        Skip.If(OperatingSystem.IsWindows(), "a symbolic link needs a privilege there");
        var link = Path.Combine(_temp.Path, "link");
        Directory.CreateSymbolicLink(link, _temp.Path);
        var places = new FolderPlaces([Path.Combine(link, "tmp")], Path.Combine(link, "home"));

        foreach (var at in new[] { link, RepoPaths.RealPath(_temp.Path) })
        {
            Assert.Equal(FolderPlace.Temporary, places.ByPath(Path.Combine(at, "tmp", "clone")));
            Assert.Equal(FolderPlace.AgentWork, places.ByPath(Path.Combine(at, "home", ".cache", "x")));
            Assert.Equal(FolderPlace.Real, places.ByPath(Path.Combine(at, "home", "work")));
        }
    }

    [Fact]
    public void A_folder_that_becomes_a_repository_is_offered_once()
    {
        var reg = NewRegistry();
        var folder = Folder(_home, "work/app");
        var plain = reg.Record(folder, RepoIdentity.NoRepo, opened: true)!;
        _time.Advance(ProjectRegistry.TouchInterval);
        var repo = Open(reg, folder);

        reg.Review();

        Assert.Equal([repo], reg.ListOffered().Select(e => e.Key));
        Assert.NotNull(reg.Get(plain));
    }

    [Fact]
    public void An_old_key_stays_listed_while_what_is_kept_under_it_cannot_be_read()
    {
        var broken = false;
        var reg = NewRegistry(null, new OfferReason("backlog", Keys: () => broken ? null : []));
        var folder = Folder(_home, "work/app");
        var old = Open(reg, folder);
        _time.Advance(ProjectRegistry.TouchInterval);
        OpenCloned(reg, folder);
        broken = true;

        reg.Review();

        Assert.True(reg.IsOffered(old));
    }

    [Fact]
    public void A_terminal_in_an_agents_own_work_folder_does_not_offer_it_and_nothing_removes_it()
    {
        HashSet<string> filed = [];
        var running = new List<string>();
        var reg = NewRegistry(null, new OfferReason("backlog", Keys: () => filed), new OfferReason("terminals", Folders: () => running));
        var folder = Folder(_home, ".local/state/coordinator/lanes/app");
        var lane = reg.Record(folder, RepoIdentity.NoRepo, opened: true)!;
        running.Add(folder);
        Assert.False(reg.IsOffered(lane));

        _time.Advance(ProjectRegistry.TouchInterval);
        reg.Record(folder, RepoIdentity.NoRepo, opened: true);
        Assert.False(reg.IsOffered(lane));
        After(TimeSpan.FromDays(400), reg);
        Assert.False(reg.IsOffered(lane));
        Assert.NotNull(reg.Get(lane));

        filed.Add(lane);
        reg.Review();
        Assert.True(reg.IsOffered(lane));
        filed.Clear();
        reg.SetPinned(lane, true);
        reg.Review();
        Assert.True(reg.IsOffered(lane));
    }

    [Fact]
    public void A_temp_directory_that_holds_the_home_directory_or_is_the_whole_disk_makes_nothing_temporary()
    {
        var places = new FolderPlaces([Path.GetPathRoot(_home), _temp.Path], _home);
        Assert.Equal(FolderPlace.Real, places.ByPath(Path.Combine(_home, "work", "app")));
    }
}
