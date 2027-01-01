using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ClaudeAccounts;

/// <summary>
/// A sign-in on a host, driven by a scripted Claude Code: the paths of tests/Statewalk/models/checked/claude-account-switch.kdl
/// and claude-account-two-windows.kdl. No real account, and no claude is started.
/// </summary>
public sealed class ClaudeLoginsTests : IDisposable
{
    private const string A = "a@example.com", B = "b@example.com", C = "c@example.com";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private readonly TestTempDir _home = TestTempDir.Create("claude-logins");
    private readonly FakeClaude _claude = new();
    private readonly FakeTimeProvider _time = new();
    private readonly List<string> _typed = [], _signedIn = [];
    private readonly ClaudeAccountsRpcHandler _handler;
    private bool _limit = true;
    private string? _chatOn;

    public ClaudeLoginsTests()
    {
        _handler = new ClaudeAccountsRpcHandler(_claude, _time)
        {
            Home = _home, Processes = _ => [], ConfigDirOf = _ => Main,
            ChatFolder = id => id == "chat" ? _chatOn ?? Team : null, SignedIn = _signedIn.Add,
            Terminals = () => [new ClaudeTerminal("t1", "api", 10, () => _limit)],
            Type = (id, text, _) => { _typed.Add($"{id}:{text}"); return Task.FromResult<string?>(null); },
        };
        _claude.SignedIn[Main] = A;
        Directory.CreateDirectory(Team);
    }

    public void Dispose() { _handler.Dispose(); _home.Dispose(); }

    private string Main => Path.Combine(_home, ".claude");
    private string Team => Path.Combine(_home, ClaudeHost.AccountsDirName, "team");
    private ClaudeFolder Folder => new(Main, "~/.claude", true);

    private sealed class FakeClaude : IClaudeCli
    {
        public Dictionary<string, string?> SignedIn { get; } = [];
        public List<Login> Started { get; } = [];
        public List<ClaudeFolder> In { get; } = [];
        public bool Installed => true;
        public string? Link { get; set; } = ClaudeAccountRulesTests.Link(back: "http%3A%2F%2Flocalhost%3A4000%2Fcallback");
        public Task<ClaudeWho> WhoAsync(ClaudeFolder folder, CancellationToken ct) =>
            Task.FromResult(new ClaudeWho(SignedIn.GetValueOrDefault(folder.Dir), true));
        public Task<string?> UsageAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public IClaudeLoginProcess StartLogin(ClaudeFolder folder, string? email)
        {
            var login = new Login(Link);
            lock (Started) { Started.Add(login); In.Add(folder); }
            return login;
        }

        public sealed class Login(string? link) : IClaudeLoginProcess
        {
            public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <summary>What Claude Code still does as it is being ended: an Authorize that landed in the same moment.</summary>
            public Action? AsItEnds { get; set; }
            public Task<string?> LinkAsync(CancellationToken ct) => Task.FromResult(link);
            public Task<int> ExitAsync(CancellationToken ct) => Exit.Task.WaitAsync(ct);
            public void Kill() { AsItEnds?.Invoke(); AsItEnds = null; }
            public void Dispose() { }
        }
    }

    private async Task<(ClaudeLoginResponse Login, FakeClaude.Login Process)> StartAsync(string email = B)
    {
        var login = await _handler.Logins.StartAsync(Folder, email, CancellationToken.None).WaitAsync(Bound);
        return (login, _claude.Started[^1]);
    }

    private async Task<ClaudeLoginResult> EndAsync(ClaudeLoginResponse login) =>
        (await _handler.Logins.WaitAsync(login.LoginId, CancellationToken.None).WaitAsync(Bound))!;

    [Theory]
    [InlineData(B, ClaudeLoginOutcomes.Verified)]
    [InlineData(C, ClaudeLoginOutcomes.WrongAccount)]
    [InlineData(A, ClaudeLoginOutcomes.WrongAccount)]
    public async Task Authorized_IsReportedAsWhoTheFolderIsNow(string signedInAs, string outcome)
    {
        var (login, process) = await StartAsync();
        Assert.Equal(4000, login.Port);
        Assert.Equal(login.LoginId, _handler.Logins.ActiveIn(Main));
        _claude.SignedIn[Main] = signedInAs;
        process.Exit.SetResult(0);
        Assert.Equal(new ClaudeLoginResult(outcome, signedInAs), await EndAsync(login));
        Assert.Null(_handler.Logins.ActiveIn(Main));
    }

    [Fact]
    public async Task GivenUp_LeavesTheFolderAsItWas()
    {
        var (login, _) = await StartAsync();
        Assert.True(_handler.Logins.Cancel(login.LoginId));
        Assert.Equal(new ClaudeLoginResult(ClaudeLoginOutcomes.Abandoned, A), await EndAsync(login));
        Assert.False(_handler.Logins.Cancel(login.LoginId));
    }

    [Fact]
    public async Task AnAuthorizeThatLandsAsItIsGivenUp_IsReportedAsTheSwitchItMade()
    {
        var (login, process) = await StartAsync();
        process.AsItEnds = () => _claude.SignedIn[Main] = B;
        _handler.Logins.Cancel(login.LoginId);
        Assert.Equal(ClaudeLoginOutcomes.Verified, (await EndAsync(login)).Outcome);
    }

    [Fact]
    public async Task NobodyAuthorizes_ItTimesOut()
    {
        var (login, _) = await StartAsync();
        _time.Advance(ClaudeLogins.Patience);
        Assert.Equal(ClaudeLoginOutcomes.TimedOut, (await EndAsync(login)).Outcome);
    }

    [Fact]
    public async Task ASecondWindow_JoinsTheSameSignIn_AndAnotherAccountIsRefused()
    {
        var (first, process) = await StartAsync();
        var second = await _handler.Logins.StartAsync(Folder, B, CancellationToken.None).WaitAsync(Bound);
        Assert.False(first.Joined);
        Assert.Equal(first with { Joined = true }, second);
        Assert.Single(_claude.Started);
        Assert.Equal("busy", (await Assert.ThrowsAsync<ClaudeLoginRefused>(() => _handler.Logins.StartAsync(Folder, C, CancellationToken.None).WaitAsync(Bound))).Reason);
        _claude.SignedIn[Main] = B;
        process.Exit.SetResult(0);
        Assert.Equal(await EndAsync(first), await EndAsync(second));
    }

    [Fact]
    public async Task ALinkThatIsNotClaudesPage_IsRefused()
    {
        _claude.Link = "https://evil.example/?redirect_uri=http%3A%2F%2Flocalhost%3A4000%2F";
        Assert.Equal("no-link", (await Assert.ThrowsAsync<ClaudeLoginRefused>(() => StartAsync())).Reason);
        Assert.Null(_handler.Logins.ActiveIn(Main));
    }

    private async Task<JsonElement> AskAsync(string method, object args)
    {
        var (client, wire) = WireCapture.NewClient();
        await _handler.HandleAsync(method, client, new JsonRpcRequest(1, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None).WaitAsync(Bound);
        return wire.Frames[^1];
    }

    private static string? Reason(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    [Fact]
    public async Task OnlyTheLocalWindow_SignsIn_AndOnlyIntoAFolderOfThisHost()
    {
        foreach (var m in new[] { ClaudeAccountMethods.State, ClaudeAccountMethods.Usage, ClaudeAccountMethods.LoginWait, ClaudeAccountMethods.Login, ClaudeAccountMethods.LoginCancel, ClaudeAccountMethods.Announce, ClaudeAccountMethods.Resume })
            Assert.Equal("window-only", Reason(await AskAsync(m, new { dir = Main, email = B })));
        Assert.Equal("window-only", Reason(await AskAsync(ClaudeAccountMethods.Login, new { window = true, remote = true, dir = Main, email = B })));
        Assert.Equal("unknown-folder", Reason(await AskAsync(ClaudeAccountMethods.Login, new { window = true, dir = Path.Combine(_home, "x"), email = B })));
        Assert.Equal("bad-request", Reason(await AskAsync(ClaudeAccountMethods.Login, new { window = true, dir = Main, email = "--console" })));
        Assert.Empty(_claude.Started);
        Assert.Equal(4000, (await AskAsync(ClaudeAccountMethods.Login, new { window = true, dir = Main, email = B })).GetProperty("result").GetProperty("port").GetInt32());
    }

    /// <summary>The Sign in button of a signed-out chat: no email, and the folder is the host's to know.</summary>
    [Fact]
    public async Task AChat_IsSignedInWhereItRuns_AsWhoeverTheUserIs()
    {
        Assert.Equal("window-only", Reason(await AskAsync(ClaudeAccountMethods.Login, new { processId = "chat" })));
        Assert.Equal("unknown-chat", Reason(await AskAsync(ClaudeAccountMethods.Login, new { window = true, processId = "other", dir = Main, email = B })));
        Assert.Empty(_claude.Started);

        var login = (await AskAsync(ClaudeAccountMethods.Login, new { window = true, processId = "chat" })).GetProperty("result").Deserialize<ClaudeLoginResponse>()!;
        Assert.Equal(login.LoginId, _handler.Logins.ActiveIn(Team));
        _claude.SignedIn[Team] = C;
        _claude.Started[^1].Exit.SetResult(0);
        Assert.Equal(new ClaudeLoginResult(ClaudeLoginOutcomes.Verified, C), await EndAsync(login));
        Assert.Equal([Team], _signedIn);
    }

    /// <summary>Claude Code may keep a sign-in under the name of the folder it was given, so the chat's own name is the one to give it.</summary>
    [SkippableFact]
    public async Task AChatOnAFolderNamedThroughALink_SignsInUnderThatName_AndItIsStillTheSameFolder()
    {
        Skip.If(OperatingSystem.IsWindows(), "a symbolic link needs a privilege there");
        var real = RepoPaths.RealPath(Team);
        var link = Path.Combine(_home, "link");
        Directory.CreateSymbolicLink(link, _home);
        _chatOn = Path.Combine(link, ClaudeHost.AccountsDirName, "team");

        var login = (await AskAsync(ClaudeAccountMethods.Login, new { window = true, processId = "chat" })).GetProperty("result").Deserialize<ClaudeLoginResponse>()!;

        Assert.Equal(login.LoginId, _handler.Logins.ActiveIn(real));
        Assert.Equal(_chatOn, ClaudeCli.StartInfo("claude", _claude.In[^1], "auth", "login").Environment["CLAUDE_CONFIG_DIR"]);
        _claude.SignedIn[real] = C;
        _claude.Started[^1].Exit.SetResult(0);
        Assert.Equal(new ClaudeLoginResult(ClaudeLoginOutcomes.Verified, C), await EndAsync(login));
        Assert.Equal([real], _signedIn);
    }

    [Fact]
    public async Task GivenUp_NobodyIsToldOfASignIn()
    {
        var login = await _handler.Logins.StartAsync(Folder, null, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(A, login.Email); // who the folder still names: its browser profile is known by it
        Assert.True((await _handler.Logins.StartAsync(Folder, null, CancellationToken.None).WaitAsync(Bound)).Joined);
        Assert.Equal("busy", (await Assert.ThrowsAsync<ClaudeLoginRefused>(() => _handler.Logins.StartAsync(Folder, B, CancellationToken.None).WaitAsync(Bound))).Reason);
        _handler.Logins.Cancel(login.LoginId);
        Assert.Equal(ClaudeLoginOutcomes.Abandoned, (await EndAsync(login)).Outcome);
        Assert.Empty(_signedIn);
    }

    [Fact]
    public async Task Resume_TypesOnlyIntoASessionThatStillSaysItStopped()
    {
        async Task<string> Resume(string id) => (await AskAsync(ClaudeAccountMethods.Resume, new { window = true, processIds = new[] { id } }))
            .GetProperty("result").GetProperty("results")[0].GetRawText();
        Assert.Contains("\"sent\":true", await Resume("t1"));
        Assert.Equal(["t1:continue"], _typed);
        _limit = false;
        Assert.Contains("not-stopped", await Resume("t1"));
        Assert.Contains("gone", await Resume("t9"));
        Assert.Single(_typed);
    }

    [Fact]
    public async Task State_NamesEachFoldersAccount()
    {
        _claude.SignedIn[Team] = C;
        var folders = (await AskAsync(ClaudeAccountMethods.State, new { window = true })).GetProperty("result").GetProperty("folders");
        Assert.Equal([A, C], folders.EnumerateArray().Select(f => f.GetProperty("email").GetString()));
    }
}
