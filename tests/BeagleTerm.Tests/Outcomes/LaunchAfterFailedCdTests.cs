using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Outcomes;

/// <summary>
/// The one rule behind the command bar's "Last cd failed. Start … anyway?": a program launched from the bar right after
/// a folder change that left the shell where it was is asked about first, and nothing else ever is. Pure — no
/// runspace — so it runs in the fast gate.
/// </summary>
public sealed class LaunchAfterFailedCdTests
{
    private const string Agnt = "/home/dev/work/core/agnt";

    private static string? FailedCd(string command, string before, string after, int exit = 1, bool error = true,
        bool cancelled = false, bool abandoned = false)
        => CommandFailureVerdict.FailedFolderChange(command, before, after, exit, error, cancelled, abandoned);

    private static JsonElement? Ask(LaunchAfterFailedCd guard, bool confirmed = false)
    {
        var confirm = LaunchAfterFailedCd.Decide(guard.Current, confirmed);
        return confirm is null ? null : JsonSerializer.SerializeToElement(confirm);
    }

    private static LaunchAfterFailedCd AfterCommand(string command, string before, string after, int exit = 1,
        bool error = true, bool cancelled = false, bool abandoned = false)
    {
        var guard = new LaunchAfterFailedCd();
        guard.Started("e1");
        guard.Settled("e1", FailedCd(command, before, after, exit, error, cancelled, abandoned), after);
        return guard;
    }

    [Fact]
    public void A_launch_right_after_a_failed_cd_is_asked_about_with_the_verb_and_where_the_shell_still_is()
    {
        var confirm = Ask(AfterCommand("cd ../personal/story", Agnt, Agnt));
        Assert.NotNull(confirm);
        Assert.Equal("after-failed-cd", confirm!.Value.GetProperty("reason").GetString());
        Assert.Equal("cd", confirm.Value.GetProperty("verb").GetString());
        Assert.Equal(Agnt, confirm.Value.GetProperty("cwd").GetString());
        // No command text on the wire (the secrets SPEC): only the verb from the fixed list.
        Assert.False(confirm.Value.TryGetProperty("command", out _));
    }

    [Fact]
    public void Set_Location_counts_as_a_cd()
    {
        var confirm = Ask(AfterCommand("Set-Location /nope", Agnt, Agnt));
        Assert.Equal("Set-Location", confirm!.Value.GetProperty("verb").GetString());
    }

    [Theory]
    // A plain failed command is not a folder change.
    [InlineData("git status", Agnt, Agnt, 128, true, false, false)]
    // A cd that moved, a cd that succeeded.
    [InlineData("cd ../agnt", "/home/dev/work/core/x", Agnt, 0, false, false, false)]
    [InlineData("cd a; cd nope", "/home/dev", Agnt, 1, true, false, false)]
    // Cancelled or abandoned: the user stopped it and knows.
    [InlineData("cd /slow-mount", Agnt, Agnt, -1, true, true, false)]
    [InlineData("cd /slow-mount", Agnt, Agnt, -1, true, false, true)]
    public void Nothing_else_is_ever_asked_about(string command, string before, string after, int exit, bool error,
        bool cancelled, bool abandoned)
        => Assert.Null(Ask(AfterCommand(command, before, after, exit, error, cancelled, abandoned)));

    [Fact]
    public void A_launch_with_nothing_before_it_is_not_asked_about()
        => Assert.Null(Ask(new LaunchAfterFailedCd()));

    [Fact]
    public void A_launch_the_user_confirmed_is_not_asked_again()
        => Assert.Null(Ask(AfterCommand("cd nope", Agnt, Agnt), confirmed: true));

    [Fact]
    public void Any_command_or_launch_started_afterwards_ends_it()
    {
        var guard = AfterCommand("cd nope", Agnt, Agnt);
        guard.Started("e2");
        Assert.Null(Ask(guard));

        var launched = AfterCommand("cd nope", Agnt, Agnt);
        // A launch the user started (confirmed or not asked) is the session's latest command.
        launched.Started(null);
        Assert.Null(Ask(launched));
    }

    [Fact]
    public void A_question_the_user_cancelled_keeps_it_so_the_next_launch_asks_again()
    {
        var guard = AfterCommand("cd nope", Agnt, Agnt);
        // A cancel starts nothing: no Started call.
        Assert.NotNull(Ask(guard));
        Assert.NotNull(Ask(guard));
    }

    [Fact]
    public void A_late_verdict_of_an_earlier_command_is_not_what_the_next_launch_follows()
    {
        var guard = new LaunchAfterFailedCd();
        guard.Started("e1");
        guard.Started("e2");
        guard.Settled("e1", "cd", Agnt);
        Assert.Null(Ask(guard));

        // The latest command's own verdict is kept, and a later success clears it.
        guard.Settled("e2", "cd", Agnt);
        Assert.NotNull(Ask(guard));
        guard.Started("e3");
        guard.Settled("e3", null, Agnt);
        Assert.Null(Ask(guard));
    }
}
