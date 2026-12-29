using System.Text;
using BeagleTerm.SessionServer.Backlog;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Which files a task's text brings to the planner, and that nothing but documents does.</summary>
public sealed class PlanNamedFilesTests : IDisposable
{
    private readonly TestTempDir _home = TestTempDir.Create("plan-named");
    public void Dispose() => _home.Dispose();

    private string Write(string name, string text)
    {
        var path = Path.Combine(_home.Path, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private PlanNamedFiles Read(string prompt, string? project = null) => PlanNamedFiles.Read(prompt, _home.Path, project);
    private static string Told(PlanNamedFiles named)
    {
        var sb = new StringBuilder();
        named.Tell(sb);
        return sb.ToString();
    }

    [Fact]
    public void A_file_named_from_home_or_by_its_whole_path_is_given_once()
    {
        Write("a/COMMON.md", "the rules");
        var brief = Write("a/BRIEF.md", "the brief");
        var named = Read($"Read first: ~/a/COMMON.md.\nThen (`{brief}:12`), and ~/a/COMMON.md again.");
        Assert.Equal(["the rules", "the brief"], named.Files.Select(f => f.Text));
        Assert.Empty(named.Missing);
        Assert.Contains("the rules", Told(named));
        Assert.DoesNotContain("limit", Told(named));
    }

    [Fact]
    public void What_is_attached_is_given_before_what_is_named_and_a_picture_is_to_be_looked_at()
    {
        Write("a.md", "named");
        BacklogFile Attached(string name, string text) => new(name, Write("up/" + name, text), text.Length, null);
        var named = PlanNamedFiles.Read("Read ~/a.md", _home.Path, null,
            [Attached("log.txt", "attached"), Attached("shot.png", "png"), Attached("data.bin", "x\0y"), new("gone.txt", Path.Combine(_home.Path, "gone.txt"), 1, null)]);
        Assert.Equal(["attached", "named"], named.Files.Select(f => f.Text));
        Assert.Equal("shot.png", Assert.Single(named.Pictures).Name);
        Assert.Contains(named.MissingFirst, m => m.Contains("gone.txt"));
        Assert.Contains("data.bin", Told(named));
    }

    [Fact]
    public void What_is_no_path_outside_the_project_is_not_looked_for()
    {
        var project = Path.Combine(_home.Path, "app");
        var named = Read($"See https://example.com/docs/x.md, docs/y.md, /claude, ~/a/.../BRIEF.md, //host/s/x.md, /\\host\\s\\x.md and {Path.Combine(project, "README.md")}", project);
        Assert.Equal("", Told(named));
    }

    [Fact]
    public void A_missing_file_is_named_and_counts_as_needed_only_where_the_task_says_to_read_it_first()
    {
        var named = Read("Read first: ~/gone.md\nWrite the report to ~/out/report.html");
        Assert.Equal(["~/gone.md", "~/out/report.html"], named.Missing);
        Assert.Equal(["~/gone.md"], named.MissingFirst);
        Assert.Contains("~/gone.md", PlanNamedFiles.Problem(named.MissingFirst));
        Assert.Contains("~/out/report.html", Told(named));
    }

    [Theory]
    [InlineData("Read first: ~/a.md, ~/b.md, then write the report to ~/out.md", 2)]
    [InlineData("Read first: ~/a.md. The report goes to ~/out.md", 1)]
    [InlineData("Read this first: **~/a.md** and ~/then/write.md", 2)]
    public void What_the_same_line_says_to_write_is_not_to_be_read_first(string prompt, int first) =>
        Assert.Equal(first, Read(prompt).MissingFirst.Count);

    [Theory]
    [InlineData("**~/a.md**")]
    [InlineData("|~/a.md|")]
    [InlineData("_~/a.md_")]
    [InlineData("~/a.md#goals")]
    [InlineData("~/a.md:10-20")]
    [InlineData("~/a.md:12:3.")]
    public void A_path_is_found_however_the_text_marks_it(string prompt)
    {
        Write("a.md", "it");
        Assert.Equal("~/a.md", Assert.Single(Read(prompt).Files).Path);
    }

    [Fact]
    public void Only_documents_are_given_also_through_a_link()
    {
        Write(".ssh/id_rsa", "KEY");
        Write("settings.json", "KEY");
        Write("binary.txt", "KEY\0");
        var prompt = "~/.ssh/id_rsa ~/settings.json ~/binary.txt";
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(_home.Path, "notes.md"), Path.Combine(_home.Path, ".ssh", "id_rsa"));
            prompt += " ~/notes.md";
        }
        var named = Read(prompt);
        Assert.Empty(named.Files);
        Assert.DoesNotContain("KEY", Told(named));
        Assert.Contains("~/settings.json (only documents are given)", Told(named));
    }

    [Fact]
    public void The_limits_are_said_when_they_are_reached()
    {
        // Two bytes each, so that a cut by bytes would show.
        Write("long.md", new string('é', PlanNamedFiles.MaxChars * 3));
        var one = Assert.Single(Read("~/long.md").Files);
        Assert.Equal((new string('é', PlanNamedFiles.MaxChars), true), (one.Text, one.Cut));
        Assert.Contains("the limit is reached", Told(Read("~/long.md")));

        var names = Enumerable.Range(0, 4).Select(i => $"big{i}.md").ToList();
        names.ForEach(n => Write(n, new string('x', PlanNamedFiles.MaxChars)));
        var all = Read(string.Join(' ', names.Select(n => "~/" + n)));
        Assert.Equal(PlanNamedFiles.MaxTotalChars, all.Files.Sum(f => f.Text.Length));
        Assert.Contains("~/big3.md", Assert.Single(all.LeftOut));

        for (var i = 0; i <= PlanNamedFiles.MaxFiles; i++) Write($"s{i}.md", "x");
        Assert.Single(Read(string.Join(' ', Enumerable.Range(0, PlanNamedFiles.MaxFiles + 1).Select(i => $"~/s{i}.md"))).LeftOut);
    }
}
