using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Outcomes;

/// <summary>
/// The one rule behind the command bar's failed state: a command that failed (exit or error, never a cancel), and most
/// specifically "cd failed: still in …" — a folder-changing command, a failure signal, and a shell that did not move.
/// Pure — no runspace — so it runs in the fast gate.
/// </summary>
public sealed class CommandFailureVerdictTests
{
    private const string Home = "/home/dev";
    private const string Agnt = "/home/dev/work/core/agnt";

    private static JsonElement? Wire(object? verdict) =>
        verdict is null ? null : JsonSerializer.SerializeToElement(verdict);

    private static string? Kind(object? verdict) => Wire(verdict)?.GetProperty("kind").GetString();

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
        Assert.Equal(verb, CommandFailureVerdict.IsFolderChange(line));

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
        Assert.Null(CommandFailureVerdict.IsFolderChange(line));

    [Fact]
    public void A_cd_that_failed_and_left_the_shell_where_it_was_is_a_folder_change_failure_naming_where_it_is()
    {
        var wire = Wire(CommandFailureVerdict.Judge("cd ../personal/story", Agnt, Agnt, exitCode: 1,
            errorReported: true, cancelled: false, abandoned: false));

        Assert.NotNull(wire);
        Assert.Equal("folder-change", wire.Value.GetProperty("kind").GetString());
        Assert.Equal("cd", wire.Value.GetProperty("command").GetString());
        Assert.Equal(Agnt, wire.Value.GetProperty("cwd").GetString());
        Assert.Equal(1, wire.Value.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void Either_failure_signal_is_enough()
    {
        // ps-bash's cd sets exit 1 without a PowerShell error; Set-Location writes an error and may leave $? alone.
        Assert.Equal("folder-change", Kind(CommandFailureVerdict.Judge("cd nope", Agnt, Agnt, 1, errorReported: false, false, false)));
        Assert.Equal("folder-change", Kind(CommandFailureVerdict.Judge("Set-Location nope", Agnt, Agnt, 0, errorReported: true, false, false)));
        Assert.Equal("failed", Kind(CommandFailureVerdict.Judge("Get-Item nope", Agnt, Agnt, 0, errorReported: true, false, false)));
    }

    [Fact]
    public void A_command_that_succeeded_is_not_reported()
    {
        Assert.Null(CommandFailureVerdict.Judge("cd ..", Agnt, "/home/dev/work/core", 0, false, false, false));
        // `cd .` succeeds without moving: no failure signal, nothing to say.
        Assert.Null(CommandFailureVerdict.Judge("cd .", Agnt, Agnt, 0, false, false, false));
        Assert.Null(CommandFailureVerdict.Judge("ls", Agnt, Agnt, 0, false, false, false));
    }

    [Fact]
    public void Any_other_failing_command_is_a_plain_failure_with_its_exit_code_and_no_command_text()
    {
        var wire = Wire(CommandFailureVerdict.Judge("git push --token=abc", Agnt, Agnt, 2, false, false, false));
        Assert.NotNull(wire);
        Assert.Equal("failed", wire.Value.GetProperty("kind").GetString());
        Assert.Equal(2, wire.Value.GetProperty("exitCode").GetInt32());
        // sm.complete carries no command text (secrets SPEC): the window names it from its own block.
        Assert.False(wire.Value.TryGetProperty("command", out _));
    }

    [Fact]
    public void A_test_run_whose_tests_failed_counts_as_failed_for_the_bar()
    {
        Assert.Equal("failed", Kind(CommandFailureVerdict.Judge("dotnet test", Agnt, Agnt, 1, false, false, false)));
    }

    [Fact]
    public void A_line_that_moved_and_then_failed_is_a_plain_failure_not_still_anywhere()
    {
        Assert.Equal("failed", Kind(CommandFailureVerdict.Judge("cd ..; cd nope", Agnt, "/home/dev/work/core", 1, true, false, false)));
    }

    [Fact]
    public void A_stopped_command_is_not_a_failure()
    {
        Assert.Null(CommandFailureVerdict.Judge("cd nope", Agnt, Agnt, -1, true, cancelled: true, abandoned: false));
        Assert.Null(CommandFailureVerdict.Judge("sleep 100", Agnt, Agnt, -1, false, cancelled: true, abandoned: false));
        Assert.Null(CommandFailureVerdict.Judge("cd nope", Agnt, Agnt, -1, true, cancelled: false, abandoned: true));
    }

    [Fact]
    public void A_folder_change_with_no_start_folder_is_a_plain_failure()
    {
        Assert.Equal("failed", Kind(CommandFailureVerdict.Judge("cd nope", null, Agnt, 1, true, false, false)));
    }

    [Theory]
    [InlineData(Home, Home + "/", true)]
    [InlineData("C:\\Users\\dev", "c:\\users\\DEV\\", true)]
    [InlineData("/home/dev/Work", "/home/dev/work", false)]
    [InlineData("/", "/", true)]
    public void Folders_compare_by_their_platform_rules(string a, string b, bool same) =>
        Assert.Equal(same, CommandFailureVerdict.SameFolder(a, b));
}
