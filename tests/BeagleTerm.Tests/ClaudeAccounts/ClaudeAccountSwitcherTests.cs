using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Capabilities;
using BeagleTerm.App.ClaudeAccounts;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ClaudeAccounts;

/// <summary>
/// Switching from the card (<see cref="ClaudeAccountSwitcher"/>), over fake hosts and a fake browser: which account the card
/// names, which folders it switches, the pages in turn, and what it says of each. No real account and no browser.
/// </summary>
public sealed class ClaudeAccountSwitcherTests : IDisposable
{
    private const string Old = "old@example.com", Ai = "ai@example.com", Other = "other@example.com";
    private static readonly TimeSpan Bound = Helpers.TestTimeouts.Hang;

    private sealed class Host(string key, string label) : IClaudeAccountHost
    {
        public string Key => key;
        public string Label => label;
        public List<ClaudeAccountFolder> Folders { get; } = [];
        public ClaudeUsageResponse Usage { get; set; } = new(false, 0, [], null, null);
        public ConcurrentDictionary<string, TaskCompletionSource<ClaudeLoginResult>> Logins { get; } = new();
        public List<string> Asked { get; } = [];
        public List<string> Resumed { get; } = [];
        public string? PortTaken { get; set; }
        public bool Joined { get; set; }
        public string? Link { get; set; }
        public (string Title, string Body, string Button)? Notice { get; private set; }
        public int Held;

        public Task<ClaudeAccountStateResponse> StateAsync(bool fresh, CancellationToken ct) => Task.FromResult(new ClaudeAccountStateResponse(true, [.. Folders]));
        public int UsageReads;
        public Task<ClaudeUsageResponse> UsageAsync(CancellationToken ct) { Interlocked.Increment(ref UsageReads); return Task.FromResult(Usage); }
        public Task<ClaudeLoginResponse> LoginAsync(string dir, string email, CancellationToken ct)
        {
            lock (Asked) Asked.Add($"{dir} {email}");
            Logins[dir] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return Task.FromResult(new ClaudeLoginResponse(dir, Link ?? ClaudeAccountRulesTests.Link(back: "http%3A%2F%2Flocalhost%3A4000%2Fcallback", more: "&for=" + Uri.EscapeDataString(key + dir)), 4000, Joined));
        }
        public async Task<ClaudeLoginResponse> ChatLoginAsync(string processId, CancellationToken ct)
        {
            LinkAsked.TrySetResult();
            await LinkReady.WaitAsync(ct);
            return await LoginAsync(processId, "", ct) with { Email = ChatEmail };
        }
        /// <summary>The CLI takes a while to say its page.</summary>
        public Task LinkReady { get; set; } = Task.CompletedTask;
        public TaskCompletionSource LinkAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Who the chat's folder still names, though its sign-in no longer holds.</summary>
        public string? ChatEmail { get; set; }
        public Task<ClaudeLoginResult> LoginWaitAsync(string id, CancellationToken ct) => Logins[id].Task.WaitAsync(ct);
        public Task LoginCancelAsync(string id, CancellationToken ct) { Logins[id].TrySetResult(new(ClaudeLoginOutcomes.Abandoned, Old)); return Task.CompletedTask; }
        public Task ResumeAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            Resumed.AddRange(ids);
            for (var i = 0; i < Folders.Count; i++) Folders[i] = Folders[i] with { Sessions = [.. Folders[i].Sessions.Select(s => s with { StoppedOnLimit = false })] };
            return Task.CompletedTask;
        }
        public Task AnnounceAsync((string Title, string Body, string Button)? n, CancellationToken ct) { Notice = n; return Task.CompletedTask; }
        public string? HoldPort(int port, object holder) { if (PortTaken is null) Interlocked.Increment(ref Held); return PortTaken; }
        public void ReleasePort(int port, object holder) => Interlocked.Decrement(ref Held);

        /// <summary>The user presses Authorize in a profile signed in as <paramref name="who"/>.</summary>
        public void Authorize(string dir, string who, string asked)
        {
            for (var i = 0; i < Folders.Count; i++) if (Folders[i].Dir == dir) Folders[i] = Folders[i] with { Email = who };
            Logins[dir].TrySetResult(new(who == asked ? ClaudeLoginOutcomes.Verified : ClaudeLoginOutcomes.WrongAccount, who));
        }
    }

    private sealed class Browsers : IProfileBrowsers
    {
        public static readonly ProfileBrowser Chrome = new("chrome", "Chrome", "/chrome", "/data");
        public ConcurrentQueue<string> Opened { get; } = new();
        public TimeSpan? Still { get; set; } = TimeSpan.FromMinutes(1);
        public bool Broken { get; set; }
        public IReadOnlyList<ProfileBrowser> Installed() => [Chrome];
        public IReadOnlyList<BrowserProfile> Profiles(ProfileBrowser browser) => [new("Default", "Main"), new("Profile 3", "ai")];
        public string NewProfileDir(ProfileBrowser browser) => "Profile 4";
        public void Open(ProfileBrowser browser, string dir, string url) { if (Broken) throw new IOException(); Opened.Enqueue($"{dir} {(url.Split("&for=") is [_, var login] ? Uri.UnescapeDataString(login) : url)}"); }
        public void OpenDefault(string url) { if (Broken) throw new IOException(); Opened.Enqueue("default"); }
        public TimeSpan? Idle() => Still;
    }

    private sealed class Wire : IMessageTransport
    {
        public ConcurrentQueue<JsonElement> Sent { get; } = new();
        public void Send(string message) => Sent.Enqueue(JsonDocument.Parse(message).RootElement.Clone());
        public event Action<string>? MessageReceived { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private readonly Host _hub = new("local", "this computer"), _box = new("u@box:22", "box");
    private readonly Browsers _browser = new();
    private readonly Wire _wire = new();
    private readonly FakeTimeProvider _time = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _on = [];
    private string? _saved = JsonSerializer.Serialize(new ClaudeAccountSettings([new(Ai, "chrome", "Profile 3")]));
    private readonly ClaudeAccountSwitcher _switcher;

    public ClaudeAccountSwitcherTests()
    {
        Use(99);
        _hub.Folders.Add(Folder("/a", Old, ("t1", true)));
        _switcher = New();
    }

    public void Dispose() => _switcher.Dispose();

    /// <summary>Turns "open by itself" on as the user does: with the figures in front of them.</summary>
    private async Task OpenByItselfAt(int percent)
    {
        await _switcher.RefreshAsync(false);
        Assert.Null(Error(await Ask("save", new { settings = new ClaudeAccountSettings([new(Ai, "chrome", "Profile 3")], OpenAt: percent) })));
    }

    private ClaudeAccountSwitcher New()
    {
        var s = new ClaudeAccountSwitcher(new MessageSender(_wire, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), () => [_hub, _box], _browser, () => _saved, j => _saved = j, _time)
            { HostOf = id => id == "sm-box" ? _box : null };
        s.Register((type, act) => _on[type] = act);
        return s;
    }

    private static ClaudeAccountFolder Folder(string dir, string? email, params (string Id, bool Stopped)[] sessions) =>
        new(dir, dir[1..], dir == "/a", email, [.. sessions.Select(s => new ClaudeAccountSession(s.Id, s.Id, s.Stopped))]);

    private static ClaudeAccountUse Uses(string email, double pct, bool blocked = false, double room = 0) =>
        new("claude:" + email, email, "on", room, blocked, [new("week", pct, 1_000), new("5h", pct / 2, 500)]);

    private void Use(double old, string? pick = Ai, bool aiBlocked = false) =>
        _hub.Usage = new(true, 1, [Uses(Old, old), Uses(Ai, 12, aiBlocked, 30), Uses(Other, 40, room: 5)], pick is null ? null : "claude:" + pick, null);

    private async Task<JsonElement> Ask(string type, object? args = null)
    {
        await _on["claude-accounts:" + type](JsonSerializer.SerializeToElement(args ?? new { })).WaitAsync(Bound);
        return _wire.Sent.Last(m => m.GetProperty("type").GetString() is { } t && t.StartsWith("claude-accounts:" + type + ":", StringComparison.Ordinal));
    }

    private static string? Error(JsonElement reply) => reply.GetProperty("payload").TryGetProperty("error", out var e) ? e.GetString()
        : reply.GetProperty("payload").TryGetProperty("message", out e) ? e.GetString() : null;

    private JsonElement State() => JsonSerializer.SerializeToElement(_switcher.Snapshot());
    private JsonElement Card() => State().GetProperty("card");
    private string? Status(int row = 0) => Card().ValueKind == JsonValueKind.Null ? null : Card().GetProperty("targets")[row].GetProperty("status").GetString();

    private static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow + Bound;
        while (!done()) { Assert.True(DateTime.UtcNow < until, "It never happened"); await Task.Delay(10); }
    }

    [Fact]
    public async Task At99Percent_TheCardNamesTheAccountTheNextOneAndWhatRunsOnIt()
    {
        _hub.Folders.Add(Folder("/idle", Old));
        _box.Folders.Add(Folder("/a", Old, ("b1", false), ("b2", true)));
        _box.Folders.Add(Folder("/ai", Ai));
        await _switcher.RefreshAsync(false);
        var card = Card();
        Assert.Equal((Old, "low", 99d, "week"), (card.GetProperty("email").GetString(), card.GetProperty("level").GetString(), card.GetProperty("usedPct").GetDouble(), card.GetProperty("window").GetString()));
        Assert.Equal((Ai, true), (card.GetProperty("next").GetProperty("email").GetString(), card.GetProperty("next").GetProperty("suggested").GetBoolean()));
        Assert.Equal(["local/a:True", "u@box:22/a:True", "local/idle:False"], card.GetProperty("targets").EnumerateArray()
            .Select(t => $"{t.GetProperty("hostKey").GetString()}{t.GetProperty("dir").GetString()}:{t.GetProperty("required").GetBoolean()}"));
        Assert.True(card.GetProperty("targets")[1].GetProperty("newSessionsReady").GetBoolean());
        Assert.Contains("Authorize has to be pressed there; it cannot be done from a phone", _hub.Notice!.Value.Body);
        Assert.Contains("- b2 on box", _hub.Notice.Value.Body);
        Assert.Empty(_browser.Opened);
    }

    [Theory]
    [InlineData(98, null, null)]
    [InlineData(75, 75, "early")]
    [InlineData(74, 75, null)]
    [InlineData(100, null, "out")]
    public async Task TheLevelIsTheUsersOwnPercent(double used, int? early, string? level)
    {
        Use(used);
        Assert.Null(Error(await Ask("save", new { settings = new ClaudeAccountSettings([new(Old, Early: early)]) })));
        await _switcher.RefreshAsync(false);
        Assert.Equal(level, Card().ValueKind == JsonValueKind.Null ? null : Card().GetProperty("level").GetString());
    }

    private Task<JsonElement> SignIn() => Ask("signIn", new { sessionManagerId = "sm-box", processId = "chat" });
    private static string? Outcome(JsonElement reply) => reply.GetProperty("payload").GetProperty("outcome").GetString();

    [Theory]
    [InlineData(null, "default")]
    [InlineData(Other, "default")] // it has no profile
    [InlineData(Ai, "Profile 3 u@box:22chat")]
    public async Task ASignedOutChat_SignsInOnItsOwnHost_InTheAccountsBrowserWhenThatIsKnown(string? names, string opened)
    {
        _box.ChatEmail = names;
        var asked = SignIn();
        await Until(() => !_browser.Opened.IsEmpty);
        Assert.Equal([opened], _browser.Opened);
        Assert.Equal(1, _box.Held);
        Assert.False(asked.IsCompleted);
        _box.Logins["chat"].SetResult(new(ClaudeLoginOutcomes.Verified, Ai));
        Assert.Equal(ClaudeLoginOutcomes.Verified, Outcome(await asked));
        Assert.Equal(0, _box.Held);
        Assert.Empty(_hub.Asked);
    }

    [Fact]
    public async Task ASignInOfAChat_CanBeGivenUp()
    {
        var asked = SignIn();
        await Until(() => !_browser.Opened.IsEmpty);
        await _on["claude-accounts:signInCancel"](JsonSerializer.SerializeToElement(new { processId = "chat" })).WaitAsync(Bound);
        Assert.Equal(ClaudeLoginOutcomes.Abandoned, Outcome(await asked));
        Assert.Equal(0, _box.Held);
    }

    [Fact]
    public async Task GivenUpBeforeItsPageIsThere_NothingOpens_AndTheHostsLoginEnds()
    {
        var link = new TaskCompletionSource();
        _box.LinkReady = link.Task;
        var asked = SignIn();
        await _box.LinkAsked.Task.WaitAsync(Bound);
        Assert.True((await Ask("signInCancel", new { processId = "chat" })).GetProperty("payload").GetProperty("cancelled").GetBoolean());
        Assert.Equal(ClaudeLoginOutcomes.Abandoned, Outcome(await asked));
        link.SetResult();
        await Until(() => _box.Logins.ContainsKey("chat"));
        Assert.Equal(ClaudeLoginOutcomes.Abandoned, (await _box.LoginWaitAsync("chat", CancellationToken.None).WaitAsync(Bound)).Outcome);
        Assert.Empty(_browser.Opened);
        Assert.Equal(0, _box.Held);
    }

    [Fact]
    public async Task ASignInAnotherWindowStarted_GoesOnThere_WhenThisOneGivesUp()
    {
        _box.Joined = true;
        var asked = SignIn();
        await Until(() => !_browser.Opened.IsEmpty);
        await Ask("signInCancel", new { processId = "chat" });
        Assert.Equal(ClaudeLoginOutcomes.Abandoned, Outcome(await asked));
        Assert.False(_box.Logins["chat"].Task.IsCompleted);
        Assert.Equal(0, _box.Held);
    }

    [Fact]
    public async Task ASignInOfAChatThatCannotOpen_LeavesNothingBehind()
    {
        Assert.NotNull(Error(await Ask("signIn", new { sessionManagerId = "gone", processId = "chat" })));
        _box.Link = "https://evil.example/";
        Assert.Contains("not opened", Error(await SignIn()));
        _box.Link = null;
        _box.PortTaken = "Port 4000 is taken here";
        Assert.Contains("Port 4000 is taken here", Error(await SignIn()));
        _box.PortTaken = null;
        _browser.Broken = true;
        Assert.Contains("could not be opened", Error(await SignIn()));
        Assert.Empty(_browser.Opened);
        Assert.Equal(0, _box.Held);
        Assert.Equal(ClaudeLoginOutcomes.Abandoned, (await _box.LoginWaitAsync("chat", CancellationToken.None).WaitAsync(Bound)).Outcome);
    }

    [Fact]
    public async Task AnAccountNothingRunsOn_RaisesNoCard()
    {
        _hub.Folders[0] = Folder("/a", Old);
        await _switcher.RefreshAsync(false);
        Assert.Equal(JsonValueKind.Null, Card().ValueKind);
        Assert.Null(_hub.Notice);
    }

    [Fact]
    public async Task TheNextAccount_IsNeverOneThatIsFull()
    {
        Use(99, aiBlocked: true);
        await _switcher.RefreshAsync(false);
        Assert.Equal((Other, false), (Card().GetProperty("next").GetProperty("email").GetString(), Card().GetProperty("next").GetProperty("suggested").GetBoolean()));
    }

    [Fact]
    public async Task OnePress_OpensThePagesInTurn_AndResumesOnlyWhenAsked()
    {
        _box.Folders.Add(Folder("/a", Old, ("b1", true)));
        await _switcher.RefreshAsync(false);
        Assert.Null(Error(await Ask("switch")));
        await Until(() => _browser.Opened.Count == 1 && Status(1) == "next");
        Assert.Equal(["Profile 3 local/a"], _browser.Opened);
        _hub.Authorize("/a", Ai, Ai);
        await Until(() => _browser.Opened.Count == 2);
        Assert.Equal("verified", Status());
        _box.Authorize("/a", Ai, Ai);
        await Until(() => Status(1) == "verified" && _hub.Held == 0 && _box.Held == 0);
        Assert.Empty(_hub.Resumed);
        await Ask("resume");
        Assert.Equal(["t1"], _hub.Resumed);
        Assert.Equal(["b1"], _box.Resumed);
        Assert.Equal(0, Card().GetProperty("targets")[0].GetProperty("stopped").GetArrayLength());
        await Until(() => _hub.Notice is null);
    }

    [Fact]
    public async Task ASessionThatStoppedWhileThePageWaited_IsResumedToo()
    {
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => _browser.Opened.Count == 1);
        _hub.Folders[0] = Folder("/a", Old, ("t1", true), ("t2", true));
        _hub.Authorize("/a", Ai, Ai);
        await Until(() => Status() == "verified");
        await Ask("resume");
        Assert.Equal(["t1", "t2"], _hub.Resumed);
    }

    [Fact]
    public async Task AProfileSignedInAsSomebodyElse_IsNamed_AndTheOtherPagesAreNotOpened()
    {
        _box.Folders.Add(Folder("/a", Old, ("b1", true)));
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => _browser.Opened.Count == 1 && Status(1) == "next");
        _hub.Authorize("/a", Other, Ai);
        await Until(() => Status(1) == "abandoned");
        Assert.Equal(("wrong-account", Other), (Status(), Card().GetProperty("targets")[0].GetProperty("detail").GetString()));
        Assert.Single(_browser.Opened);
        await Ask("resume");
        Assert.Empty(_hub.Resumed);
        Assert.Equal(Old, _box.Folders[0].Email);
    }

    [Fact]
    public async Task APortInUse_OrABrowserThatDoesNotOpen_EndsTheLoginAndSaysSo()
    {
        _hub.PortTaken = "Port 4000 is in use on the window's computer";
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => Status() == "failed");
        Assert.StartsWith("Port 4000 is in use", Card().GetProperty("targets")[0].GetProperty("detail").GetString());
        Assert.True(_hub.Logins["/a"].Task.IsCompleted);
        _hub.PortTaken = null;
        _browser.Broken = true;
        await Ask("switch");
        await Until(() => Card().GetProperty("targets")[0].GetProperty("detail").GetString() == "Chrome could not be opened");
        // The port is let go of once the card has said why, not before.
        await Until(() => _hub.Held == 0);
    }

    [Fact]
    public async Task WithNoProfileChosen_NothingStarts_AndItSaysWhatToDo()
    {
        await Ask("save", new { settings = new ClaudeAccountSettings([]) });
        await _switcher.RefreshAsync(false);
        Assert.Contains($"Choose a browser profile for {Ai}", Error(await Ask("switch")));
        Assert.Empty(_hub.Asked);
    }

    [Fact]
    public async Task ByItself_OnlyWhenTheUserSetIt_AndNeverOverSomeoneAtWork()
    {
        await _switcher.RefreshAsync(false);
        Assert.Empty(_hub.Asked);
        await OpenByItselfAt(99);
        _browser.Still = TimeSpan.FromSeconds(1);
        await _switcher.RefreshAsync(false);
        await Until(() => Status() == "ready");
        Assert.Empty(_browser.Opened);
        await Ask("switch");
        await Until(() => _browser.Opened.Count == 1 && Status() == "waiting");
        await Ask("cancel", new { hostKey = "local", dir = "/a" });
        await Until(() => Status() == "abandoned");
        // Once for one shortage: it is the user's to press again.
        await _switcher.RefreshAsync(false);
        await _switcher.RefreshAsync(false);
        Assert.Single(_hub.Asked);
    }

    [Fact]
    public async Task ByItself_WhenTheUserIsAway_ThePageOpens_AndUnknownCountsAsAtWork()
    {
        await OpenByItselfAt(90);
        await _switcher.RefreshAsync(false);
        await Until(() => _browser.Opened.Count == 1);
        _browser.Still = null;
        using var second = New();
        await second.RefreshAsync(false);
        await Until(() => _hub.Asked.Count == 2);
        await Task.Delay(50);
        Assert.Single(_browser.Opened);
    }

    [Fact]
    public async Task ALoginAnotherWindowStarted_OpensNoSecondPage()
    {
        (_hub.Joined, _hub.PortTaken) = (true, "in use");
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => Status() == "waiting");
        Assert.Empty(_browser.Opened);
        _hub.Authorize("/a", Ai, Ai);
        await Until(() => Status() == "verified");
    }

    [Fact]
    public async Task ClosingTheCard_HoldsForThatShortage_AndUsedUpAsksAgain()
    {
        await _switcher.RefreshAsync(false);
        await Ask("close");
        await _switcher.RefreshAsync(false);
        Assert.Equal(JsonValueKind.Null, Card().ValueKind);
        await Until(() => _hub.Notice is null);
        Use(100);
        await _switcher.RefreshAsync(false);
        Assert.Equal("out", Card().GetProperty("level").GetString());
    }

    [Fact]
    public async Task TheNoticesButton_DoesWhatTheCardsDoes()
    {
        await _switcher.RefreshAsync(false);
        _switcher.SwitchRequested();
        await Until(() => _browser.Opened.Count == 1);
    }

    [Fact]
    public async Task ANewProfile_IsOpenedAtClaude_AndRemembered()
    {
        await Ask("createProfile", new { email = Other, browser = "chrome" });
        Assert.Equal(["Profile 4 https://claude.ai/"], _browser.Opened);
        Assert.Equal("Profile 4", ClaudeAccountSwitcher.Read(_saved).Accounts.Single(a => a.Email == Other).Profile);
    }

    [Fact]
    public async Task SettingsThatCannotBe_AreRefused()
    {
        foreach (var bad in new ClaudeAccountSettings[] { new([new(Old, Threshold: 0)]), new([new(Old, Early: 99)]), new([new(Old), new(Old.ToUpperInvariant())]), new([new(Old, "chrome")]), new([new(Old, "chrome", "../x")]), new([], 101) })
            Assert.NotNull(Error(await Ask("save", new { settings = bad })));
        Assert.Equal(Ai, ClaudeAccountSwitcher.Read(_saved).Accounts.Single().Email);
        Assert.Empty(ClaudeAccountSwitcher.Read("nonsense").Accounts);
    }

    [Fact]
    public async Task FromATerminal_AProfileCanBeSetAndTheCardShown_ButNoPageOpened()
    {
        Task<WindowHub.Answer> Call(string cmd, object args) => _switcher.AnswerAsync(cmd, JsonSerializer.SerializeToElement(args));
        Assert.True((await Call("claude.profile", new { email = Other, profile = "main" })).Ok);
        Assert.StartsWith("That account has a profile", (await Call("claude.profile", new { email = Other, profile = "ai" })).Detail);
        Assert.Equal("Default", ClaudeAccountSwitcher.Read(_saved).Accounts.Single(a => a.Email == Other).Profile);
        Assert.Equal("No browser profile has that name", (await Call("claude.profile", new { email = Old, profile = "nope" })).Detail);
        await _switcher.RefreshAsync(false);
        await Ask("close");
        var shown = await Call("claude.card", new { });
        Assert.Equal(Old, shown.Result!.Value.GetProperty("card").GetProperty("email").GetString());
        Assert.DoesNotContain("this computer", shown.Result.Value.GetRawText());
        Assert.Equal("unsupported", (await Call("claude.switch", new { })).Reason);
        Assert.Empty(_browser.Opened);
        Assert.Empty(_hub.Asked);
    }

    [Fact]
    public async Task ThePagesOwnPercent_CountsBelowTheCards()
    {
        Use(75);
        await OpenByItselfAt(75);
        await _switcher.RefreshAsync(false);
        await Until(() => _browser.Opened.Count == 1);
        Assert.Equal("early", Card().GetProperty("level").GetString());
    }

    [Fact]
    public async Task AFinishedSwitchLeftOpen_MakesWayForTheNextAccountThatRunsOut()
    {
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => _browser.Opened.Count == 1);
        _hub.Authorize("/a", Ai, Ai);
        await Until(() => Status() == "verified");
        _hub.Usage = new(true, 2, [Uses(Old, 100, true), Uses(Ai, 99), Uses(Other, 40, room: 5)], "claude:" + Other, null);
        await _switcher.RefreshAsync(false);
        Assert.Equal((Ai, Other, "offered"), (Card().GetProperty("email").GetString(), Card().GetProperty("next").GetProperty("email").GetString(), Status()));
    }

    [Theory]
    [InlineData("https://evil.example/oauth/authorize")]
    [InlineData(null)]
    public async Task AHostsLink_IsCheckedHereBeforeItIsOpened(string? link)
    {
        // The second case is Claude's own page, returning to another port than the host said.
        _hub.Link = link ?? ClaudeAccountRulesTests.Link(back: "http%3A%2F%2Flocalhost%3A4001%2Fcallback");
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => Status() == "failed");
        Assert.Empty(_browser.Opened);
        Assert.True(_hub.Logins["/a"].Task.IsCompleted);
    }

    [Theory]
    [InlineData("waiting", Ai)]
    [InlineData(ClaudeLoginOutcomes.Verified, Other)]
    public async Task AHostsWordForTheOutcome_IsNotTakenAsItIs(string outcome, string email)
    {
        await _switcher.RefreshAsync(false);
        await Ask("switch");
        await Until(() => _browser.Opened.Count == 1);
        _hub.Logins["/a"].TrySetResult(new(outcome, email));
        await Until(() => Status() == "failed");
    }

    [Fact]
    public async Task ByItself_EveryPageLooksWhetherTheUserIsAtWork()
    {
        _box.Folders.Add(Folder("/a", Old, ("b1", true)));
        await OpenByItselfAt(99);
        await _switcher.RefreshAsync(false);
        await Until(() => _browser.Opened.Count == 1 && Status(1) == "next");
        _browser.Still = TimeSpan.Zero;
        _hub.Authorize("/a", Ai, Ai);
        await Until(() => Status(1) == "ready");
        Assert.Single(_browser.Opened);
    }

    [Fact]
    public async Task ByItself_OnlyOnTheWordOfTheHostTheUserHadBeforeThem()
    {
        await OpenByItselfAt(99);
        Assert.Equal("local", ClaudeAccountSwitcher.Read(_saved).OpenOnWordOf);
        // This computer no longer answers, and another host says the account is used up.
        (_box.Usage, _hub.Usage) = (new(true, 2, [Uses(Old, 100), Uses(Ai, 1)], "claude:" + Ai, null), new(false, 0, [], null, null));
        await _switcher.RefreshAsync(false);
        Assert.Equal("out", Card().GetProperty("level").GetString());
        await Task.Delay(50);
        Assert.Empty(_hub.Asked);
        Assert.Empty(_browser.Opened);
        // What the page sends cannot say otherwise.
        await Ask("save", new { settings = new ClaudeAccountSettings([new(Ai, "chrome", "Profile 3")], OpenAt: 99, OpenOnWordOf: "u@box:22") });
        Assert.Equal("local", ClaudeAccountSwitcher.Read(_saved).OpenOnWordOf);
    }

    [Fact]
    public async Task ManyQuestionsFromTerminals_ReadTheHostsOnce()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _switcher.AnswerAsync("claude.accounts", null))).WaitAsync(Bound);
        await _switcher.AnswerAsync("claude.accounts", null);
        Assert.Equal(1, _hub.UsageReads);
    }
}
