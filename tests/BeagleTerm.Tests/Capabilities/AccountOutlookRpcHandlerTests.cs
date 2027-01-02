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
        Assert.Equal(["alice", "no name", "credit"], answer.Accounts.Select(a => a.Name));
        Assert.Equal(("ok", (long?)At, (double?)30, (long?)(At + 50 * Hour)), (answer.Accounts[0].State, answer.Accounts[0].AsOf, answer.Accounts[0].LeftPct, answer.Accounts[0].RefillsAt));
        Assert.Equal([new AccountLimit("5h", 80, At + Hour, false), new AccountLimit("week", 30, At + 50 * Hour, false)], answer.Accounts[0].Limits);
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
        // Only a certain end stops work nobody asked for; another provider's account never does.
        var shortage = await Shortage();
        Assert.Equal(emptyUntil is { } h ? Start.AddHours(h) : null, shortage?.LastsUntil);
        if (shortage is not null) Assert.Equal((Start.AddHours(50), "alice"), (shortage.RefillsAt, Assert.Single(shortage.Names)));
        Assert.Null(await Shortage("codex"));
    }

    private Task<AccountShortage?> Shortage(string provider = "claude") => _handler.ShortageAsync(provider, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

    private void SaysOnHub(params string[] accounts)
    {
        var json = $$"""{"at":{{_time.GetUtcNow().ToUnixTimeMilliseconds()}},"here":"hub","accounts":[{{string.Join(',', accounts)}}]}""";
        _answer = _ => Task.FromResult<HostToolOutput?>(new(json, 0));
    }

    /// <summary>A Claude account with a week only. <paramref name="ends"/>: when it runs out at the slower pace, in hours; -1: in use, and it lasts; null: not in use.</summary>
    private static string Claude(string name, double used, int refill, int? ends = null, string hosts = "\"hub\"", string extra = "") =>
        $$"""{"id":"claude:{{name}}","tool":"claude","label":"{{name}}@example.com","hosts":[{{hosts}}],"windows":[{{Window("week", used, At + refill * Hour)}}]{{extra}}"""
        + (ends is not { } e ? "" : e < 0 ? ""","use":{"now":true}""" : $$""","use":{"now":true,"emptyAt":{"from":{{At + e * Hour / 2}},"to":{{At + e * Hour}} } }""") + "}";

    /// <summary>28 December 2026: one account that would run out stopped the queue while another had 98 % left.</summary>
    [Theory]
    [InlineData("\"hub acct:bob\"", "", false)]
    [InlineData("\"hub\"", "", false)]
    [InlineData("\"far\"", "", true)] // Only another host is signed in to it.
    [InlineData("\"hub win\"", "", true)] // Nor can this side of the computer use the other's.
    [InlineData("", "", true)]
    [InlineData("\"hub\"", ",\"loginEnds\":{\"hub\":1}", true)] // That sign-in has ended.
    [InlineData("\"hub\"", ",\"away\":{\"readAt\":1766400000000}", true)] // An old reading.
    [InlineData("\"hub\"", ",\"capPct\":5", true)] // The user keeps the rest for themselves.
    public async Task OneAccountThatRunsOut_IsNoShortage_WhileAnotherThisHostMayUseHasRoom(string hosts, string extra, bool isShort)
    {
        SaysOnHub(Claude("alice", 33, 80, ends: 33), Claude("bob", 2, 150, hosts: hosts, extra: extra));
        Assert.Equal(isShort, await Shortage() is not null);
    }

    [Theory]
    [InlineData(80, 50, 30L)] // 50 % in 20 hours; the cap leaves bob 25 %, which is 10 hours more.
    [InlineData(29, 50, null)] // alice refills before.
    [InlineData(80, 75, 20L)] // bob is at the cap.
    public async Task AccountsAreTakenTogether_AtThePaceMeasured_UpToTheCap(int refill, int bobUsed, long? until)
    {
        SaysOnHub(Claude("alice", 50, refill, ends: 20), Claude("bob", bobUsed, 100, extra: ",\"capPct\":75"));
        var shortage = await Shortage();
        Assert.Equal(until is { } h ? Start.AddHours(h) : null, shortage?.LastsUntil);
        if (shortage is not null) Assert.Equal(["alice", "bob"], shortage.Names);
    }

    [Fact]
    public async Task TwoInUse_AddTheirPaces_AndOneThatLastsIsEnough()
    {
        // 2 % and 1 % an hour, 90 % left.
        SaysOnHub(Claude("alice", 60, 90, ends: 20), Claude("bob", 50, 100, ends: 50));
        Assert.Equal(Start.AddHours(30), (await Shortage())?.LastsUntil);
        _time.Advance(AccountOutlookRules.Fresh);
        SaysOnHub(Claude("alice", 60, 90, ends: 20), Claude("bob", 99.5, 100, ends: -1));
        Assert.NotNull(await Shortage());
        _time.Advance(AccountOutlookRules.Fresh);
        SaysOnHub(Claude("alice", 60, 90, ends: 20), Claude("bob", 50, 100, ends: -1));
        Assert.Null(await Shortage());
    }

    [Fact]
    public async Task WithNothingLeftOnAnyAccount_TheFirstRefillIsSaid_AndOldFiguresStopNobody()
    {
        SaysOnHub(Claude("alice", 100, 80), Claude("bob", 85, 60, extra: ",\"capPct\":85"));
        var shortage = await Shortage();
        Assert.Equal((null, Start.AddHours(60)), (shortage!.LastsUntil, shortage.RefillsAt));
        Assert.DoesNotContain("@", string.Join(' ', shortage.Names));
        _time.Advance(AccountOutlookRules.Fresh);
        _answer = _ => Task.FromResult<HostToolOutput?>(null);
        Assert.Null(await Shortage());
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

        Assert.Equal(["alice", "carol", "router"], accounts.Select(a => a.Name));
        Assert.Equal(["old", "ok", "old"], accounts.Select(a => a.State));
        Assert.Equal((30, At), (accounts[0].LeftPct, accounts[0].AsOf));
        Assert.Equal((90, At), (accounts[2].LeftPct, accounts[2].AsOf));
    }

    [Theory]
    [InlineData(1, 72, 10, 10L)] // The five hours refill before the week runs out: it does run out.
    [InlineData(4, 72, 2, 2L)]
    [InlineData(100, 72, 80, null)] // Before the five hours refill, but not before the week does.
    public async Task TheWeeksEnd_IsMeasuredAgainstTheWeek_NotTheLimitWithLeastLeft(int fiveHourRefill, int weekRefill, int from, long? emptyFrom)
    {
        Says(Row("claude:1", "claude", "alice", Window("5h", 75, At + fiveHourRefill * Hour) + "," + Window("week", 50, At + weekRefill * Hour),
            $$$""","use":{"now":true,"emptyAt":{"from":{{{At + from * Hour}}}}}"""));
        var account = Assert.Single((await Ask()).Accounts);
        Assert.Equal((25, At + fiveHourRefill * Hour), (account.LeftPct, account.RefillsAt));
        Assert.Equal((At + emptyFrom * Hour, emptyFrom is null ? null : "week"), (account.EmptyFrom, account.EmptyLimit));
    }

    /// <summary>ai-usage's memory of a reading has lost which limits are of one model.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneModelsUsedUpShare_NeverReadsAsAnEmptyAccount_WhenItCannotBeRead(bool readBefore)
    {
        string Windows(string scope) => Window("5h", 20, At + Hour) + "," + Window("week", 40, At + 50 * Hour) + "," + Window("Fable week", 100, At + 50 * Hour, scope);
        if (readBefore)
        {
            Says(Row("claude:1", "claude", "alice", Windows(",\"scope\":\"fable\"")));
            Assert.Equal(60, Assert.Single((await Ask()).Accounts).LeftPct);
            _time.Advance(AccountOutlookRules.Fresh);
        }
        Says(Row("claude:1", "claude", "alice", Windows(""), $$""","away":{"readAt":{{At}}}"""));
        var account = Assert.Single((await Ask()).Accounts);
        Assert.Equal(("old", 60), (account.State, account.LeftPct));
        Assert.Equal(readBefore ? (bool?)true : null, account.Limits[2].OneModel);
    }

    [Theory]
    [InlineData(3, 50, 0)] // The five hours are used up: nothing runs on it, whatever the week has left.
    [InlineData(-1, 50, 60)]
    [InlineData(3, -1, 0)]
    public async Task AUsedUpWholeAccountLimit_IsSaid_WhenItCannotBeRead(int fiveHourRefill, int weekRefill, double left)
    {
        Says(Row("claude:1", "claude", "alice", Window("5h", 100, At + fiveHourRefill * Hour) + "," + Window("week", 40, At + weekRefill * Hour),
            $$""","away":{"readAt":{{At - 5 * Hour}}}"""));
        Assert.Equal(left, Assert.Single((await Ask()).Accounts).LeftPct);
    }

    [Fact]
    public async Task AnEndThatHasPassed_IsNotSaidAnyMore()
    {
        const long Minute = Hour / 60;
        Says(Alice($$$""","use":{"now":true,"emptyAt":{"from":{{{At + Minute}}},"to":{{{At + 3 * Minute}}}}}"""));
        Assert.NotNull(Assert.Single((await Ask()).Accounts).EmptyFrom);
        _time.Advance(TimeSpan.FromMinutes(4));
        var account = Assert.Single((await Ask()).Accounts);
        Assert.Equal(("ok", null, null), (account.State, account.EmptyFrom, account.EmptyLimit));
    }

    [Theory]
    [InlineData("agy:carol@example.com", "agy", "carol@example.com", "carol")]
    [InlineData("opencode-go:workspace", "opencode-go", "workspace", "workspace")]
    public async Task ANameThatTheIdIsMadeFrom_IsAName(string id, string provider, string label, string shown)
    {
        Says(Row(id, provider, label, Window("week", 5, null)));
        var account = Assert.Single((await Ask()).Accounts);
        // Whose it is tells two of one name apart on two hosts; the address itself stays here.
        Assert.Equal((shown, label.Contains('@') ? "example" : null), (account.Name, account.Whose));
    }

    [Fact]
    public async Task ALabelThatIsTheAccountsNumber_IsNoName_AndAKnownNameStays()
    {
        Says(Alice(), Row("codex:11111111-2222-3333-4444-555555555555", "codex", "11111111", Window("week", 5, null)));
        Assert.Equal(["alice", "no name"], (await Ask()).Accounts.Select(a => a.Name));
        _time.Advance(AccountOutlookRules.Fresh);
        Says(Row("claude:1", "claude", null, ""));
        Assert.Equal("alice", (await Ask()).Accounts[0].Name);
    }

    [Fact]
    public async Task ALimitThatStartedAnewSinceItWasRead_DoesNotSpeakForTheAccount()
    {
        Says(Row("claude:1", "claude", "alice", Window("5h", 95, At + Hour) + "," + Window("week", 40, At + 50 * Hour)));
        Assert.Equal(5, Assert.Single((await Ask()).Accounts).LeftPct);
        _time.Advance(TimeSpan.FromHours(2));
        _answer = _ => Task.FromResult<HostToolOutput?>(null);
        var account = Assert.Single((await Ask()).Accounts);
        Assert.Equal(("old", 60, At + 50 * Hour), (account.State, account.LeftPct, account.RefillsAt));
    }

    [Fact]
    public async Task AReadThatThrows_CountsAsATry_AndLosesNothing()
    {
        Says(Alice());
        await Ask();
        _time.Advance(AccountOutlookRules.Fresh);
        _answer = _ => Task.FromException<HostToolOutput?>(new InvalidOperationException("alice@example.com"));
        for (var i = 0; i < 3; i++)
            Assert.Equal(("old", 30, "alice"), (await Ask()).Accounts.Select(a => (a.State, a.LeftPct, a.Name)).Single());
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public async Task AnErrorCutInsideACharacter_StillSaysTurnedAway()
    {
        // Half an emoji: valid JSON that is no text.
        Says(Alice(), Row("codex:1", "codex", @"\ud83d", "", ""","error":"HTTP 429: \ud83d" """));
        Assert.Equal("ok", (await Ask()).Accounts[0].State);
        // The wait is this host's own: what was read is not called old for it.
        _time.Advance(AccountOutlookRules.PauseAfter(1) - TimeSpan.FromSeconds(1));
        Assert.Equal("ok", (await Ask()).Accounts[0].State);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task WhatHadNoFiguresOrATokensId_IsNotKeptOnceItIsGone()
    {
        Says(Row("claude:declared:alice", "claude", "alice", ""), Row("claude:0123456789ab", "claude", "claude 0123456789ab", Window("week", 5, null)));
        Assert.Equal(2, (await Ask()).Accounts.Count);
        _time.Advance(AccountOutlookRules.Fresh);
        Says(Row("claude:1", "claude", "alice@example.com", Window("week", 5, null)));
        Assert.Equal("alice", Assert.Single((await Ask()).Accounts).Name);
    }

    [Fact]
    public async Task NothingRead_IsNotNobodySignedIn()
    {
        _answer = _ => Task.FromResult<HostToolOutput?>(new($$"""{"at":{{At}},"accounts":[],"hostErrors":[{"host":"cellar","error":"no route"}]}""", 0));
        var text = (await Ask()).Text;
        Assert.Contains("could not be read", text);
        Assert.DoesNotContain("cellar", text);
    }

    [Fact]
    public async Task TheAnswer_HoldsNoAddressAndNoAccountNumber()
    {
        Says(Row("claude:11111111-2222-3333-4444-555555555555", "claude", "alice@example.com", Window("week", 5, null)),
            Row("claude:2", "claude", "alice@example.org", Window("week", 5, null)), Row("claude:3", "claude", "alice@example.net", Window("week", 5, null)),
            Row("claude:4", "claude", "bob@example.com", Window("week", 5, null)), Row("codex:5", "codex", "alice@example.com", Window("week", 5, null)));
        var first = (await Ask()).Accounts;
        Assert.Equal(["alice (example)", "alice (example) 2", "alice (example) 3", "bob", "alice"], first.Select(a => a.Name));
        var json = JsonSerializer.Serialize(first);
        Assert.DoesNotContain("@", json);
        Assert.DoesNotContain("555555555555", json);
        Assert.Equal(5, first.Select(a => a.Id).Distinct().Count());
        Assert.Equal(first.Select(a => a.Id), (await Ask()).Accounts.Select(a => a.Id));
    }

    /// <summary>The same on every computer, so it must hold nothing that can be tried out and nothing that changes with the next sign-in.</summary>
    [Theory]
    [InlineData("claude:11111111-2222-3333-4444-555555555555", true)]
    [InlineData("codex:11111111-2222-3333-4444-555555555555", true)]
    [InlineData("opencode:credit:0123456789ab", true)] // Of a key that stays.
    [InlineData("claude:0123456789ab", false)] // Of a token.
    [InlineData("agy:0123456789ab", false)]
    [InlineData("agy:alice@example.com", false)]
    [InlineData("claude:declared:alice@example.com", false)]
    [InlineData("claude:declared:0123456789ab", false)]
    [InlineData("opencode-go:workspace", false)]
    public async Task TheIdentity_IsGivenOnlyForWhatLastsAndCannotBeGuessed(string id, bool given)
    {
        Says(Row(id, id.Split(':')[0], "alice@example.com", Window("week", 5, null)));
        var account = Assert.Single((await Ask()).Accounts);
        Assert.Equal(given, account.Identity is not null);
        if (account.Identity is not { } identity) return;
        Assert.Matches("^[0-9a-f]{32}$", identity);
        // Pinned: a daemon of another version or computer has to say the same.
        if (id.StartsWith("claude:", StringComparison.Ordinal)) Assert.Equal("9ad8ac0c0c8771a98fe18ab83368fd9f", identity);
        Assert.NotEqual(AccountOutlookRules.Identity(id[..^1] + "0"), identity);
    }

    [Fact]
    public async Task ASetBackClock_MakesNoReadingFresh()
    {
        var clock = new BackwardClock(Start);
        var handler = new AccountOutlookRpcHandler(new AiUsageCli(_ => "/x/ai-usage", (args, _) => { lock (_asked) _asked.Add(""); return _answer(args); }), clock);
        Says(Alice());
        await handler.OutlookAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        clock.Now = Start - TimeSpan.FromHours(3);
        await handler.OutlookAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(2, _asked.Count);
    }

    private sealed class BackwardClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task WhileAiUsageIsBeingReplaced_WhatWasReadStands()
    {
        var there = true;
        var handler = new AccountOutlookRpcHandler(new AiUsageCli(_ => there ? "/x/ai-usage" : null, (args, _) => _answer(args)), _time);
        Says(Alice());
        await handler.OutlookAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        there = false;
        var answer = await handler.OutlookAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        Assert.True(answer.Available);
        Assert.Equal(("old", 30), answer.Accounts.Select(a => (a.State, a.LeftPct)).Single());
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
