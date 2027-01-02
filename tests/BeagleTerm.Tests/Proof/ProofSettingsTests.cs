using BeagleTerm.SessionServer.Proof;
using Xunit;

namespace BeagleTerm.Tests.Proof;

/// <summary>proof.kdl: what a computer and a project want, and what becomes private in a text.</summary>
public sealed class ProofSettingsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("proof-settings");
    public void Dispose() => _temp.Dispose();

    private ProofSettings Read(string text, out string? problem)
    {
        File.WriteAllText(Path.Combine(_temp.Path, ProofSettings.FileName), text);
        var file = ProofSettings.In(_temp.Path, _ => { });
        problem = file.Problem;
        return file.Now;
    }

    [Fact]
    public void A_project_changes_only_what_it_names()
    {
        var settings = Read("video \"never\"\nproject \"video=always,report=when-it-applies folder:/my app\"\nold-videos \"when-full\"\n", out var problem);
        Assert.Null(problem);
        Assert.Equal([new(ProofKinds.Video, false), new(ProofKinds.Presentation, false), new(ProofKinds.Report, true), new(ProofKinds.PressRelease, true)], settings.AsksOf("folder:/my app"));
        Assert.DoesNotContain(settings.AsksOf("folder:/other"), a => a.Kind == ProofKinds.Video);
        Assert.Equal(new OldVideos(WhenFull: true), settings.OldVideos);
    }

    [Theory]
    [InlineData("video \"sometimes\"")]
    [InlineData("project \"video=never\"")]
    [InlineData("project \"photo=never folder:/app\"")]
    [InlineData("old-videos \"0\"")]
    [InlineData("host-gb \"many\"")]
    [InlineData("private \"ab\"")]
    [InlineData("writer \"claude:opus\"")]
    [InlineData("reviewer \"gpt\"")]
    public void A_line_that_can_not_be_understood_is_said_and_changes_nothing(string line)
    {
        Assert.Equal(new ProofSettings(), Read(line, out var problem));
        Assert.Contains(ProofSettings.FileName, problem);
    }

    [Fact]
    public void What_a_project_wants_moves_with_it_unless_the_new_one_wants_something()
    {
        Read("project \"video=never folder:/a\"\nproject \"video=always folder:/b\"\nproject \"report=never folder:/c\"\n", out _);
        var file = ProofSettings.In(_temp.Path, _ => { });
        Assert.Null(ProofSettings.MoveProject(file, "folder:/a", "repo:x"));
        Assert.Null(ProofSettings.MoveProject(file, "folder:/b", "folder:/c"));
        Assert.Null(ProofSettings.MoveProject(file, "folder:/none", "folder:/d"));
        var projects = ProofSettings.In(_temp.Path, _ => { }).Now.Projects;
        Assert.Equal(["folder:/c", "repo:x"], projects.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((ProofWish.Never, ProofWish.Never), (projects["repo:x"][ProofKinds.Video], projects["folder:/c"][ProofKinds.Report]));
    }

    [Fact]
    public void Private_names_are_taken_out_of_a_text_and_counted()
    {
        var (text, withheld) = ProofText.Clean(
            "Acme Corp and ACME CORP on Box-Seven read /home/dev/app/x; acme corporation stays, box-sevens too. <img src=\"data:image/png;base64,abc/seven+AAAA\">",
            ["Acme Corp", "seven"], machine: "box-seven", home: "/home/dev");
        Assert.Equal("[private] and [private] on [private] read ~/app/x; acme corporation stays, box-sevens too. <img src=\"data:image/png;base64,abc/seven+AAAA\">", text);
        Assert.Equal(4, withheld);
    }
}
