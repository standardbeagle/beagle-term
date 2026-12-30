using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>Who makes, takes back and answers an agent's word that it needs the user at its prompt.</summary>
public class PromptHoldTests
{
    private static readonly DateTime T0 = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

    private static PromptHold Holding()
    {
        var hold = new PromptHold();
        hold.Said("Type /login", T0);
        return hold;
    }

    private static ProgramStatusProtocol.Report Status(string state, string? id = null) => new(state, Id: id, Msg: "Sign in first");

    [Fact]
    public void Only_a_prompt_the_user_typed_since_ends_it()
    {
        var hold = new PromptHold();
        hold.Typed(byUser: true); // the prompt of the turn in which it is said
        hold.Said("Type /login", T0);
        hold.Prompted(T0.AddSeconds(1));
        Assert.NotNull(hold.Now);
        hold.Typed(byUser: true);
        hold.Typed(byUser: false);
        hold.Prompted(T0.AddSeconds(2));
        Assert.NotNull(hold.Now);
        hold.Typed(byUser: true);
        hold.Prompted(T0.AddSeconds(-1)); // a hook that lands late
        Assert.NotNull(hold.Now);
        hold.Typed(byUser: true);
        hold.Prompted(T0.AddSeconds(3));
        Assert.Null(hold.Now);
    }

    [Fact]
    public void A_programs_blocked_status_holds_until_that_program_says_otherwise()
    {
        var hold = new PromptHold();
        hold.Reported(Status(ProgramStatusProtocol.Blocked), app: null, T0);
        Assert.Equal("Sign in first", hold.Now?.Words);
        // The agent's own records on the same terminal, and another program's.
        hold.Reported(Status(ProgramStatusProtocol.Done), app: "claude-code", T0.AddSeconds(1));
        hold.Reported(Status(ProgramStatusProtocol.Done, "build"), app: null, T0.AddSeconds(1));
        Assert.NotNull(hold.Now);
        hold.Reported(Status(ProgramStatusProtocol.Clear), app: null, T0.AddSeconds(2));
        Assert.Null(hold.Now);
    }

    /// <summary>A clear names no app, and takes the records beneath the one it addresses as well.</summary>
    [Theory]
    [InlineData("a/b", null, true)]
    [InlineData("a/b", "a", true)]
    [InlineData("a/b", "a/b", true)]
    [InlineData("a/b", "", false)]
    [InlineData("a/b", "b", false)]
    [InlineData(null, null, true)]
    public void A_clear_ends_what_a_named_program_needs(string? blocked, string? cleared, bool ends)
    {
        var hold = new PromptHold();
        hold.Reported(Status(ProgramStatusProtocol.Blocked, blocked), app: "deploy", T0);
        hold.Reported(Status(ProgramStatusProtocol.Clear, cleared), app: "deploy", T0.AddSeconds(1));
        Assert.Equal(ends, hold.Now is null);
    }

    [Fact]
    public void A_program_that_goes_on_leaves_what_the_agent_needs()
    {
        var hold = Holding();
        hold.Reported(Status(ProgramStatusProtocol.Blocked), app: "deploy", T0.AddSeconds(1));
        hold.Reported(Status(ProgramStatusProtocol.Working), app: null, T0.AddSeconds(2));
        Assert.Equal("Type /login", hold.Now?.Words);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("antigravity")]
    public void A_dialog_of_the_agents_own_makes_none(string app)
    {
        var hold = new PromptHold();
        hold.Reported(Status(ProgramStatusProtocol.Blocked), app, T0);
        Assert.Null(hold.Now);
    }

    [Fact]
    public void A_programs_status_does_not_take_back_what_the_agent_said_itself()
    {
        var hold = Holding();
        hold.Reported(Status(ProgramStatusProtocol.Clear), app: null, T0.AddSeconds(1));
        Assert.NotNull(hold.Now);
    }
}
