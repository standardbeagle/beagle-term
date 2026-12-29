using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.AiUsage;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>Which Claude account an agent starts on, as <c>ai-usage pace --agent</c> says, and what is made of an answer that names none.</summary>
public sealed class ClaudeAgentAccountsTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _asked = [];
    private Func<Task<HostToolOutput?>> _answer = () => Task.FromResult<HostToolOutput?>(null);

    private ClaudeAgentAccounts Accounts(bool installed = true) => new(new AiUsageCli(_ => installed ? "/x/ai-usage" : null, (args, _) =>
    {
        _asked.Add(string.Join(' ', args));
        return _answer();
    }), _time);

    private void Says(string json, int exitCode = 0) => _answer = () => Task.FromResult<HostToolOutput?>(new(json, exitCode));

    [Theory]
    [InlineData("/home/dev/.claude-accounts/ai")]
    [InlineData("")] // the default folder
    public async Task TheFolderIsTheOneThePickerNames(string folder)
    {
        Says($$"""{"accounts":[{"id":"a"}],"pick":"a","launch":"{{folder}}"}""");
        Assert.Equal((folder, null), await Accounts().PickAsync(CancellationToken.None));
        Assert.Equal(["pace --agent --here --json"], _asked);
    }

    [Fact]
    public async Task WithEveryAccountUsedUpThereIsNone_AndTheReasonIsKeptForWhoWaits()
    {
        Says("""{"accounts":[{"id":"a"}],"why":"alice: 86% used, agents stop at 85%"}""", exitCode: 1);
        var accounts = Accounts();
        var (folder, none) = await accounts.PickAsync(CancellationToken.None);
        Assert.Null(folder);
        Assert.Contains("alice: 86% used, agents stop at 85%", none);
        Assert.Equal(none, accounts.NoneBecause);

        Says("""{"accounts":[{"id":"a"}],"pick":"a","launch":""}""");
        await accounts.PickAsync(CancellationToken.None);
        Assert.Null(accounts.NoneBecause);
    }

    /// <summary>No answer is not "any account will do": the default one may be the one agents must leave alone.</summary>
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 1)]
    [InlineData("not json", 0)]
    [InlineData("""{"accounts":[{"id":"a"}],"pick":"a"}""", 0)]
    public async Task AnAnswerThatCannotBeReadNamesNone(string? said, int exitCode)
    {
        _answer = () => Task.FromResult(said is null ? null : new HostToolOutput(said, exitCode));
        var (folder, none) = await Accounts().PickAsync(CancellationToken.None);
        Assert.Null(folder);
        Assert.NotNull(none);
    }

    /// <summary>A host with nothing to choose from starts its agents as it always did.</summary>
    [Theory]
    [InlineData(false, "", 0)]
    [InlineData(true, "", 2)] // an ai-usage from before --agent
    [InlineData(true, """{"accounts":[],"why":"no Claude account is signed in here"}""", 1)] // an API key, say
    public async Task WhereNoAccountsAreKnown_NothingIsHeldBack(bool installed, string said, int exitCode)
    {
        Says(said, exitCode);
        Assert.Equal((null, null), await Accounts(installed).PickAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ALookAsksOnceAMinute()
    {
        Says("""{"accounts":[{"id":"a"}],"why":"all used up"}""", exitCode: 1);
        var accounts = Accounts();
        await accounts.LookAsync(CancellationToken.None);
        await accounts.LookAsync(CancellationToken.None);
        Assert.Single(_asked);
        _time.Advance(TimeSpan.FromMinutes(1));
        await accounts.LookAsync(CancellationToken.None);
        Assert.Equal(2, _asked.Count);
        Assert.Contains("all used up", accounts.NoneBecause);
    }
}
