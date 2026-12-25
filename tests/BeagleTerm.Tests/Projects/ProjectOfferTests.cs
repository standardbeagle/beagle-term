using BeagleTerm.Capabilities;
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

    private ProjectRegistry NewRegistry(string? db = null, params OfferReason[] reasons) => NewRegistry(db, ProjectRegistry.MaxProjects, reasons);

    private ProjectRegistry NewRegistry(int max, params OfferReason[] reasons) => NewRegistry(null, max, reasons);

    private ProjectRegistry NewRegistry(string? db, int max, OfferReason[] reasons)
    {
        var offer = new ProjectOffer(new FolderPlaces([_tmp], _home, () => _mounts, () => _fstab));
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
    public void A_project_opened_again_while_it_is_being_retired_stays_also_after_a_restart()
    {
        var db = Path.Combine(_temp.Path, "data", "projects.db");
        var folder = Folder(_tmp, "clone");
        var reg = NewRegistry(db);
        var key = Open(reg, folder);
        List<string> said = [];
        reg.Changed += _ => said.Add("changed");
        reg.Removed += (_, why) => said.Add(why);
        reg.SavingForTest = () =>
        {
            reg.SavingForTest = null;
            Assert.Null(reg.Get(key)); // it was on its way out
            Open(reg, folder);
        };

        After(ProjectOffer.TemporaryKeep, reg);

        Assert.NotNull(reg.Get(key));
        Assert.NotNull(NewRegistry(db).Get(key));
        // The last thing a window hears of it is that it is there.
        Assert.Contains("retired", said);
        Assert.Equal("changed", said[^1]);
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

    [Fact]
    public void A_temp_directory_that_holds_the_home_directory_or_is_the_whole_disk_makes_nothing_temporary()
    {
        var places = new FolderPlaces([Path.GetPathRoot(_home), _temp.Path], _home);
        Assert.Equal(FolderPlace.Real, places.ByPath(Path.Combine(_home, "work", "app")));
    }
}
