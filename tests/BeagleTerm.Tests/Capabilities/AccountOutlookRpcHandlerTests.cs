using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.AccountOutlook;
using BeagleTerm.SessionServer.Capabilities.AiUsage;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary><c>accounts.outlook</c> against a fake ai-usage: every account is listed, and the providers are asked rarely.</summary>
public sealed class AccountOutlookRpcHandlerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(1_766_500_000_000);
    private static readonly long At = Start.ToUnixTimeMilliseconds();
    private const long Hour = 3_600_000;

    private readonly FakeTimeProvider _time = new(Start);
    private readonly List<string> _asked = [];
    private Func<string[], Task<HostToolOutput?>> _answer = _ => Task.FromResult<HostToolOutput?>(null);
    private readonly AccountOutlookRpcHandler _handler;

    public AccountOutlookRpcHandlerTests() => _handler = new(new AiUsageCli(_ => "/x/ai-usage", (args, _) =>
    {
        lock (_asked) _asked.Add(string.Join(' ', args));
        return _answer(args);
    }), _time);

    private Task<AccountOutlookResponse> Ask() => _handler.OutlookAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    private void Says(params string[] accounts)
    {
        var json = $$"""{"at":{{_time.GetUtcNow().ToUnixTimeMilliseconds()}},"accounts":[{{string.Join(',', accounts)}}]}""";
        _answer = _ => Task.FromResult<HostToolOutput?>(new(json, 0));
    }

    private static string Window(string name, double used, long? resets, string extra = "") =>
        $$"""{"name":"{{name}}","usedPct":{{used}}{{(resets is { } r ? $",\"resetsAt\":{r}" : "")}}{{extra}}}""";

    private static string Row(string id, string tool, string? label, string windows, string extra = "") =>
        $$"""{"id":"{{id}}","tool":"{{tool}}"{{(label is null ? "" : $",\"label\":\"{label}\"")}},"hosts":[],"windows":[{{windows}}]{{extra}}}""";

    private static string Alice(string extra = "") =>
        Row("claude:1", "claude", "alice", Window("5h", 20, At + Hour) + "," + Window("week", 70, At + 50 * Hour), extra);

    [Fact]
    public async Task EveryProvidersAccounts_WithTheLimitThatEndsFirst()
    {
        Says(Alice(), Row("agy:1", "agy", "", Window("model", 95, At + Hour, ",\"scope\":\"m\"") + "," + Window("5h", 40, null)),
            Row("opencode:1", "opencode", "credit", """{"name":"balance","remaining":5}"""));
        var answer = await Ask();

        Assert.True(answer.Available);
        Assert.Null(answer.Text);
        Assert.Equal(["claude", "agy", "opencode"], answer.Accounts.Select(a => a.Provider));
        Assert.Equal(["alice", "agy:1", "credit"], answer.Accounts.Select(a => a.Name));
        Assert.Equal(("ok", (long?)At, (double?)30, (long?)(At + 50 * Hour)), (answer.Accounts[0].State, answer.Accounts[0].AsOf, answer.Accounts[0].LeftPct, answer.Accounts[0].RefillsAt));
        Assert.Equal([new AccountLimit("5h", 80, At + Hour), new AccountLimit("week", 30, At + 50 * Hour)], answer.Accounts[0].Limits);
        // One model's share does not stop the account.
        Assert.Equal((60, null), (answer.Accounts[1].LeftPct, answer.Accounts[1].RefillsAt));
        Assert.Equal(2, answer.Accounts[1].Limits.Count);
        Assert.Equal(("unknown", null), (answer.Accounts[2].State, answer.Accounts[2].LeftPct));
    }

    [Theory]
    [InlineData(10, 20L, 10L, 20L)]
    [InlineData(10, null, 10L, null)] // At a slower rate it lasts.
    [InlineData(60, 70L, null, null)] // Not before it refills.
    public async Task WhenItRunsOut_IsSaidOnlyBeforeTheRefill(int from, long? to, long? emptyFrom, long? emptyUntil)
    {
        var until = to is { } t ? $",\"to\":{At + t * Hour}" : "";
        Says(Alice($$$""","use":{"now":true,"emptyAt":{"at":{{{At + 15 * Hour}}},"from":{{{At + from * Hour}}}{{{until}}}}}"""));
        var account = Assert.Single((await Ask()).Accounts);
        Assert.Equal((At + emptyFrom * Hour, At + emptyUntil * Hour), (account.EmptyFrom, account.EmptyUntil));
    }

    [Fact]
    public async Task AnAccountThatCannotBeReadNow_KeepsItsLastFiguresAndTheirTime()
    {
        Says(Alice($$""","error":"access token expired","away":{"readAt":{{At - 9 * Hour}}}"""),
            Row("claude:2", "claude", "bob", "", ""","away":{}"""));
        var accounts = (await Ask()).Accounts;
        Assert.Equal(("old", (long?)(At - 9 * Hour), (double?)30), (accounts[0].State, accounts[0].AsOf, accounts[0].LeftPct));
        Assert.Equal(("bob", "unknown", null), (accounts[1].Name, accounts[1].State, accounts[1].AsOf));
    }

    [Fact]
    public async Task AnAccountOnceSeen_StaysListed()
    {
        Says(Alice(), Row("opencode:1", "opencode", "router", Window("day", 10, null)), Row("codex:aaa", "codex", "carol", Window("week", 1, null)));
        await Ask();
        _time.Advance(AccountOutlookRules.Fresh);
        // One without figures, one gone, one signed in again under another id.
        Says(Row("claude:1", "claude", "alice", ""), Row("codex:bbb", "codex", "carol", Window("week", 2, null)));
        var accounts = (await Ask()).Accounts;

        Assert.Equal(["claude:1", "codex:bbb", "opencode:1"], accounts.Select(a => a.Id));
        Assert.Equal(["old", "ok", "old"], accounts.Select(a => a.State));
        Assert.Equal((30, At), (accounts[0].LeftPct, accounts[0].AsOf));
        Assert.Equal((90, At), (accounts[2].LeftPct, accounts[2].AsOf));
    }

    [Fact]
    public async Task EveryoneShares_OneReadInFiveMinutes()
    {
        var hold = new TaskCompletionSource<HostToolOutput?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = _ => hold.Task;
        var asks = Enumerable.Range(0, 5).Select(_ => Ask()).ToList();
        hold.SetResult(new($$"""{"at":{{At}},"accounts":[{{Alice()}}]}""", 0));
        await Task.WhenAll(asks);
        _time.Advance(AccountOutlookRules.Fresh - TimeSpan.FromSeconds(1));
        await Ask();
        Assert.Equal("--json --max-age 300", Assert.Single(_asked));

        _time.Advance(TimeSpan.FromSeconds(1));
        await Ask();
        Assert.Equal(2, _asked.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurnedAwayOrFailed_KeepsTheFigures_AndWaitsLongerEachTime(bool turnedAway)
    {
        Says(Alice());
        await Ask();
        _time.Advance(AccountOutlookRules.Fresh);
        if (turnedAway) Says(Row("claude:1", "claude", "alice", "", ""","error":"HTTP 429: slow down" """));
        else _answer = _ => Task.FromResult<HostToolOutput?>(null);

        foreach (var minutes in new[] { 10, 20, 40, 40 })
        {
            var before = _asked.Count;
            var account = Assert.Single((await Ask()).Accounts);
            Assert.Equal(("old", (long?)At, (double?)30), (account.State, account.AsOf, account.LeftPct));
            _time.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            await Ask();
            Assert.Equal(before + 1, _asked.Count);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Says(Alice());
        Assert.Equal("ok", Assert.Single((await Ask()).Accounts).State);
        _time.Advance(AccountOutlookRules.Fresh);
        var asked = _asked.Count;
        await Ask();
        Assert.Equal(asked + 1, _asked.Count);
    }

    [Fact]
    public async Task AVersionWithoutMaxAge_IsAskedPlainly()
    {
        _answer = args => Task.FromResult<HostToolOutput?>(args.Contains("--max-age") ? new("", 2) : new($$"""{"at":{{At}},"accounts":[{{Alice()}}]}""", 0));
        Assert.Single((await Ask()).Accounts);
        Assert.Equal(["--json --max-age 300", "--json"], _asked);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"accounts":[]}""")]
    public async Task AnUnreadableAnswer_IsSaid_NotAnError(string text)
    {
        _answer = _ => Task.FromResult<HostToolOutput?>(new(text, 0));
        var answer = await Ask();
        Assert.True(answer.Available);
        Assert.Empty(answer.Accounts);
        Assert.Contains("could not be read", answer.Text);
    }

    [Fact]
    public async Task WithoutAiUsage_ThatIsTheAnswer()
    {
        var handler = new AccountOutlookRpcHandler(new AiUsageCli(_ => null), _time);
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        await handler.HandleAsync("accounts.outlook", client, new JsonRpcRequest(1, "accounts.outlook", null), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        var result = JsonDocument.Parse(output.ToArray()).RootElement.GetProperty("result");
        Assert.False(result.GetProperty("available").GetBoolean());
        Assert.Contains("ai-usage is not installed", result.GetProperty("text").GetString());
        Assert.Equal(0, result.GetProperty("accounts").GetArrayLength());
    }

    [Fact]
    public async Task TheClaudeAccounts_StillComeFromPace()
    {
        if (OperatingSystem.IsWindows()) return; // The stand-in is a shell script.
        using var dir = TestTempDir.Create("ai-usage-cli");
        var tool = Path.Combine(dir.Path, "ai-usage");
        // It ends with 1 when every account is over its pace; what it prints counts all the same.
        File.WriteAllText(tool, "#!/bin/sh\necho \"$*\"\nexit 1\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var cli = new BeagleTerm.SessionServer.Capabilities.ClaudeAccounts.ClaudeCli(name => name == "ai-usage" ? tool : null);
        Assert.Equal("pace --json\n", await cli.UsageAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
    }
}
