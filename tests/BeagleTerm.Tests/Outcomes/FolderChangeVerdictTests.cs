using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Outcomes;

/// <summary>
/// The one rule behind the command bar's "cd failed: still in …": a folder-changing command, a failure signal, and
/// a shell that did not move. Pure — no runspace — so it runs in the fast gate.
/// </summary>
public sealed class FolderChangeVerdictTests
{
    private const string Home = "/home/dev";
    private const string Agnt = "/home/dev/work/core/agnt";

    private static JsonElement? Wire(object? verdict) =>
        verdict is null ? null : JsonSerializer.SerializeToElement(verdict);

    [Theory]
    [InlineData("cd ../personal/story", "cd")]
    [InlineData("  cd /nonexistent", "cd")]
    [InlineData("Set-Location C:\\nope", "Set-Location")]
    [InlineData("set-location nope", "set-location")]
    [InlineData("sl nope", "sl")]
    [InlineData("chdir nope", "chdir")]
    [InlineData("pushd nope", "pushd")]
    [InlineData("Push-Location nope", "Push-Location")]
    [InlineData("popd", "popd")]
    [InlineData("Pop-Location", "Pop-Location")]
    [InlineData("cd ../x && claude", "cd")]
    [InlineData("git fetch; cd nope", "cd")]
    [InlineData("echo a || cd nope", "cd")]
    [InlineData("& cd nope", "cd")]
    [InlineData("builtin cd nope", "cd")]
    [InlineData("Microsoft.PowerShell.Management\\Set-Location nope", "Set-Location")]
    public void Recognises_a_folder_change_anywhere_in_the_line(string line, string verb) =>
        Assert.Equal(verb, FolderChangeVerdict.IsFolderChange(line));

    [Theory]
    [InlineData("ls")]
    [InlineData("claude")]
    [InlineData("echo 'cd nope'")]
    [InlineData("echo \"a; cd b\"")]
    [InlineData("git checkout cd")]
    [InlineData("cdk deploy")]
    [InlineData("")]
    [InlineData("   ")]
    public void Ignores_lines_that_change_no_folder(string line) =>
        Assert.Null(FolderChangeVerdict.IsFolderChange(line));

    [Fact]
    public void A_cd_that_failed_and_left_the_shell_where_it_was_is_reported_with_where_it_is()
    {
        var wire = Wire(FolderChangeVerdict.Judge("cd ../personal/story", Agnt, Agnt, exitCode: 1,
            errorReported: true, cancelled: false, abandoned: false));

        Assert.NotNull(wire);
        Assert.True(wire.Value.GetProperty("failed").GetBoolean());
        Assert.Equal("cd", wire.Value.GetProperty("command").GetString());
        Assert.Equal(Agnt, wire.Value.GetProperty("cwd").GetString());
    }

    [Fact]
    public void Either_failure_signal_is_enough()
    {
        // ps-bash's cd sets exit 1 without a PowerShell error; Set-Location writes an error and may leave $? alone.
        Assert.NotNull(FolderChangeVerdict.Judge("cd nope", Agnt, Agnt, 1, errorReported: false, false, false));
        Assert.NotNull(FolderChangeVerdict.Judge("Set-Location nope", Agnt, Agnt, 0, errorReported: true, false, false));
    }

    [Fact]
    public void A_cd_that_succeeded_is_not_reported()
    {
        Assert.Null(FolderChangeVerdict.Judge("cd ..", Agnt, "/home/dev/work/core", 0, false, false, false));
        // `cd .` succeeds without moving: no failure signal, nothing to say.
        Assert.Null(FolderChangeVerdict.Judge("cd .", Agnt, Agnt, 0, false, false, false));
    }

    [Fact]
    public void A_line_that_moved_and_then_failed_is_not_still_anywhere()
    {
        Assert.Null(FolderChangeVerdict.Judge("cd ..; cd nope", Agnt, "/home/dev/work/core", 1, true, false, false));
    }

    [Fact]
    public void A_failing_command_that_is_no_folder_change_is_not_reported()
    {
        Assert.Null(FolderChangeVerdict.Judge("git push", Agnt, Agnt, 1, true, false, false));
    }

    [Fact]
    public void A_stopped_command_is_not_reported()
    {
        Assert.Null(FolderChangeVerdict.Judge("cd nope", Agnt, Agnt, -1, true, cancelled: true, abandoned: false));
        Assert.Null(FolderChangeVerdict.Judge("cd nope", Agnt, Agnt, -1, true, cancelled: false, abandoned: true));
    }

    [Fact]
    public void A_command_that_never_ran_has_no_start_folder_and_is_not_reported()
    {
        Assert.Null(FolderChangeVerdict.Judge("cd nope", null, Agnt, 1, true, false, false));
    }

    [Theory]
    [InlineData(Home, Home + "/", true)]
    [InlineData("C:\\Users\\dev", "c:\\users\\DEV\\", true)]
    [InlineData("/home/dev/Work", "/home/dev/work", false)]
    [InlineData("/", "/", true)]
    public void Folders_compare_by_their_platform_rules(string a, string b, bool same) =>
        Assert.Equal(same, FolderChangeVerdict.SameFolder(a, b));
}
