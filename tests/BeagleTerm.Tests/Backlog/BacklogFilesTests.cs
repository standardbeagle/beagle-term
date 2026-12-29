using System.Text;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The files of an item: moved in whole or not at all, kept as long as the item, and never outside its own folder.</summary>
public sealed class BacklogFilesTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("backlog-files");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly BacklogFiles _files;
    private string Root => Path.Combine(_temp.Path, "backlog-files");

    public BacklogFilesTests() => _files = new BacklogFiles(Root, _time);
    public void Dispose() => _temp.Dispose();

    private AnswerFile Upload(string name, string text = "abc")
    {
        var folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "up", Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(folder, "upload");
        File.WriteAllText(path, text);
        return new AnswerFile(path, name, text.Length, null, null);
    }

    [Fact]
    public void Two_files_of_one_name_are_both_kept_whatever_their_case()
    {
        var taken = _files.Take("bl_1a", [Upload("a.png", "one"), Upload("A.PNG", "two")]);
        Assert.Equal(["a.png", "A-2.PNG"], taken.Select(f => f.Name));
        Assert.Equal(["one", "two"], taken.Select(f => File.ReadAllText(f.Path)));
        Assert.All(taken, f => Assert.Equal(Path.Combine(Root, "bl_1a"), Path.GetDirectoryName(f.Path)));
    }

    [Fact]
    public void A_name_with_a_path_in_it_stays_in_the_items_folder()
    {
        var file = Assert.Single(_files.Take("bl_1a", [Upload("../../x.txt")]));
        Assert.Equal(Path.Combine(Root, "bl_1a"), Path.GetDirectoryName(Path.GetFullPath(file.Path)));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("bl_")]
    [InlineData("bl_../x")]
    [InlineData("bl_1/2")]
    public void What_is_no_id_of_an_item_names_no_folder(string id)
    {
        Assert.Throws<ArgumentException>(() => _files.Take(id, [Upload("a.txt")]));
        _files.Drop(id, inUse: false);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void When_one_can_not_be_moved_the_others_are_the_uploads_they_were()
    {
        var (first, gone) = (Upload("a.txt", "one"), Upload("b.txt"));
        File.Delete(gone.Path);
        Assert.ThrowsAny<IOException>(() => _files.Take("bl_1a", [first, gone]));
        Assert.Equal("one", File.ReadAllText(first.Path));
        Assert.False(Directory.Exists(Path.Combine(Root, "bl_1a")));
    }

    [Fact]
    public void Files_go_with_their_item_but_a_running_agent_keeps_them_for_a_while()
    {
        var idle = Assert.Single(_files.Take("bl_1a", [Upload("a.txt")]));
        var running = Assert.Single(_files.Take("bl_2b", [Upload("a.txt")]));
        _files.Drop("bl_1a", inUse: false);
        _files.Drop("bl_2b", inUse: true);
        Assert.False(File.Exists(idle.Path));

        _files.Sweep(_ => false);
        Assert.True(File.Exists(running.Path));
        _time.Advance(BacklogFiles.OrphanKept + TimeSpan.FromMinutes(1));
        _files.Sweep(id => id == "bl_2b");
        Assert.True(File.Exists(running.Path)); // listed: as long as it is
        _time.Advance(TimeSpan.FromDays(2));
        _files.Sweep(_ => false);
        Assert.False(File.Exists(running.Path));
    }

    [Fact]
    public void The_agent_is_told_where_they_are_and_without_a_task_that_they_are_it()
    {
        var item = new BacklogItem
        {
            Id = "bl_1a", Project = "a", ProjectName = "A", Prompt = "do it", Title = "t", Priority = BacklogPriority.Normal, State = BacklogStates.Entered,
        };
        Assert.Equal("", BacklogFiles.Note(item));
        var file = new BacklogFile("a.txt", "/f/bl_1a/a.txt", 3, null);
        Assert.StartsWith("\n\nAttached files:", BacklogFiles.Note(item with { Files = [file] }));
        var alone = BacklogFiles.Note(item with { Prompt = "", Files = [file] });
        Assert.StartsWith("Your task is in the attached files.", alone);
        Assert.Contains("/f/bl_1a/a.txt", alone);
    }

    [Fact]
    public async Task The_planner_looks_at_copies_of_pictures_that_do_not_outlast_the_plan()
    {
        var picture = Assert.Single(_files.Take("bl_1a", [Upload("shot.png", "png")]));
        Assert.Null(await PlanPictures.CopyAsync([], CancellationToken.None));
        string folder;
        using (var copies = await PlanPictures.CopyAsync([picture], CancellationToken.None))
        {
            folder = copies!.Folder;
            var path = Assert.Single(copies.Paths);
            Assert.Equal("png", File.ReadAllText(path));
            Assert.NotEqual(picture.Path, path);
            var told = new StringBuilder();
            copies.Tell(told);
            Assert.Contains(path, told.ToString());
        }
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(picture.Path));
        Assert.NotNull(PlanPictures.Refusal(picture, PlanPictures.MaxPictures));
        Assert.NotNull(PlanPictures.Refusal(picture with { Bytes = PlanPictures.MaxBytes + 1 }, 0));
        Assert.Null(PlanPictures.Refusal(picture, 0));
    }
}
