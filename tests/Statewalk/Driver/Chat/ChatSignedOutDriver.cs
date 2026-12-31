using System.Collections.Concurrent;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-signed-out.kdl against a ChatQueueService, the next one over the same files, and the real <see cref="ClaudeAccountsRpcHandler"/>'s
/// sign-ins with a scripted Claude Code. The chat has one message queued behind the refused one.
///
/// Bindings:
///   open              ClaudeLogins.StartAsync in the chat's folder for no account in particular, as claudeacct.login {processId} calls it
///   finish, -again    the scripted Claude Code ends with the folder signed in
///   give-up           ClaudeLogins.Cancel
///   sign-in           a whole sign-in in the other folder
///   elsewhere         the folder is signed in, and nobody is told
///   stopped-before    a chat of its own: the queue is stopped, and the message refused after that
///   restart           the server is left alone, as after a crash; AdoptAsync at the next
///   turn-ends         OnTurnEndedAsync(done)
///   plan, call-off    what ChatQueueService.UpgradeHolds answers; the clock then runs until the queue has looked at it again
/// </summary>
sealed class ChatSignedOutDriver : IScenarioDriver
{
    public const string Fixture = "a-chat-whose-claude-is-signed-out";

    private const string Refused = "the refused message", Later = "the later message";

    private readonly string _root, _folder, _other;
    private readonly Claude _claude = new();
    private readonly List<QueueServer> _servers = [];
    private readonly ClaudeAccountsRpcHandler _accounts;
    private Task _told = Task.CompletedTask;
    private string _chat = "chat-1", _login = "SignedOut";
    private string? _open;
    private bool _stopped;
    private volatile bool _upgrade;
    private bool _calledOff;

    public ChatSignedOutDriver(string root)
    {
        _root = Path.Combine(root, "queues");
        _folder = Directory.CreateDirectory(Path.Combine(root, "home", ".claude")).FullName;
        _other = Directory.CreateDirectory(Path.Combine(root, "home", "other")).FullName;
        _accounts = new ClaudeAccountsRpcHandler(_claude)
        {
            Home = Path.Combine(root, "home"),
            SignedIn = dir => _told = Server.Queue.OnSignedInAsync(id => id == _chat && dir == _folder),
        };
    }

    private QueueServer Server => _servers[^1];

    public async Task<Reply?> StartAsync()
    {
        _servers.Add(new QueueServer(_root));
        await Server.Queue.ApplyAsync(_chat, "add", Later, null);
        await Server.RefusesAsync(_chat, Refused, ChatQueuePauses.SignedOut);
        return null;
    }

    public void Dispose()
    {
        _accounts.Dispose();
        foreach (var server in _servers) server.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "open":
                _open = await StartLoginAsync(_folder);
                _login = "Open";
                return Reply.Done();
            case "give-up":
                _accounts.Logins.Cancel(_open!);
                await EndAsync(_open!);
                _login = "SignedOut";
                return Reply.Done();
            case "finish" or "finish-held":
                await FinishAsync(_folder, _open!);
                _login = "SignedIn";
                return Reply.Done();
            case "plan":
                Server.Queue.UpgradeHolds = () => _upgrade;
                _upgrade = true;
                return Reply.Done();
            case "call-off" or "call-off-first":
                _upgrade = false;
                _calledOff = true;
                if (r.Action == "call-off") await Server.LaterAsync(() => Given(Refused) > 0);
                return Reply.Done();
            case "finish-again":
                await FinishAsync(_folder, await StartLoginAsync(_folder));
                _login = "SignedInAgain";
                return Reply.Done();
            case "sign-in":
                await FinishAsync(_other, await StartLoginAsync(_other));
                return Reply.Done();
            case "elsewhere":
                _claude.SignIn(_folder);
                _login = "Elsewhere";
                return Reply.Done();
            case "restart":
                var before = _chat;
                _servers.Add(new QueueServer(_root));
                _chat = "chat-next";
                Server.Agent.Idle[_chat] = 0;
                await Server.Queue.AdoptAsync(_chat, before, contextRestored: true);
                return Reply.Done();
            case "stopped-before":
                await Server.Queue.ForgetAsync(_chat);
                _chat = "chat-stopped";
                await Server.Queue.ApplyAsync(_chat, "add", Later, null);
                await Server.Queue.OnUserStopAsync(_chat);
                await Server.RefusesAsync(_chat, Refused, ChatQueuePauses.SignedOut);
                _stopped = true;
                return Reply.Done();
            case "continue":
                await Server.Queue.ApplyAsync(_chat, "resume", null, null);
                return Reply.Done();
            case "turn-ends":
                await Server.TurnEndsAsync(_chat);
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<string> StartLoginAsync(string dir) =>
        (await _accounts.Logins.StartAsync(new ClaudeFolder(dir, dir, dir == _folder), null, CancellationToken.None).WaitAsync(Waits.Bound)).LoginId;

    private Task FinishAsync(string dir, string login)
    {
        _claude.SignIn(dir);
        _claude.Finish(dir);
        return EndAsync(login);
    }

    private async Task EndAsync(string login)
    {
        await _accounts.Logins.WaitAsync(login, CancellationToken.None).WaitAsync(Waits.Bound);
        await _told.WaitAsync(Waits.Bound);
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Login" => Reply.Ok(LoginState()),
        "OtherFolder" => Reply.Ok(_claude.IsSignedIn(_other) ? "SignedIn" : "SignedOut"),
        "Upgrade" => Reply.Ok(_upgrade ? "Planned" : _calledOff ? "CalledOff" : "None"),
        "Server" => Reply.Ok(_servers.Count == 1 ? "First" : "Next"),
        "Queue" => Reply.Ok(QueueState()),
        "Message" => Reply.Ok(MessageState()),
        "Later" => Reply.Ok(Given(Later) > 0 ? "Sent" : Server.Lists(_chat, Later) ? "Waits" : "lost"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private int Given(string message) => _servers.Sum(s => s.Agent.Given(message));

    private string LoginState()
    {
        // While the message waits for it, the chat says so.
        var why = Server.Queue.Snapshot(_chat).Refusal?["why"] as string;
        if (Given(Refused) == 0 && why != (_upgrade && _login == "SignedIn" ? null : "signed-out")) return $"the chat says '{why}'";
        if ((_accounts.Logins.ActiveIn(_folder) is not null) != (_login == "Open")) return "the sign-in is not what was asked for";
        return _claude.IsSignedIn(_folder) == _login is "SignedIn" or "SignedInAgain" or "Elsewhere" ? _login : "the folder is not signed in as it should be";
    }

    private string QueueState() => Given(Refused) == 0 ? _stopped ? "Stopped" : "Running"
        : Server.Queue.Snapshot(_chat).Paused switch { null => "Running", ChatQueuePauses.Stopped => "Stopped", var other => other };

    private string MessageState() => Given(Refused) switch
    {
        0 => Server.Queue.Snapshot(_chat).Items.FirstOrDefault()?["text"] as string == Refused ? "Kept" : "lost",
        1 => Server.Lists(_chat, Refused) ? "sent and still listed" : "Sent",
        _ => "SentTwice",
    };

    /// <summary>A Claude Code whose sign-in ends when the driver says so.</summary>
    private sealed class Claude : IClaudeCli
    {
        private const string Link = "https://claude.ai/oauth/authorize?client_id=" + ClaudeSignInLink.ClaudeCodeClient
            + "&response_type=code&redirect_uri=http%3A%2F%2Flocalhost%3A4000%2Fcallback&state=s1";

        private readonly HashSet<string> _signedIn = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Login> _logins = new(StringComparer.Ordinal);

        public bool Installed => true;
        public void SignIn(string dir) { lock (_signedIn) _signedIn.Add(dir); }
        public bool IsSignedIn(string dir) { lock (_signedIn) return _signedIn.Contains(dir); }
        public void Finish(string dir) => _logins[dir].Exit.TrySetResult(0);

        public Task<ClaudeWho> WhoAsync(ClaudeFolder folder, CancellationToken ct) =>
            Task.FromResult(new ClaudeWho(IsSignedIn(folder.Dir) ? "dev@example.com" : null, true));
        public Task<string?> UsageAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public IClaudeLoginProcess StartLogin(ClaudeFolder folder, string? email) => _logins[folder.Dir] = new Login();

        private sealed class Login : IClaudeLoginProcess
        {
            public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task<string?> LinkAsync(CancellationToken ct) => Task.FromResult<string?>(Link);
            public Task<int> ExitAsync(CancellationToken ct) => Exit.Task.WaitAsync(ct);
            public void Kill() { }
            public void Dispose() { }
        }
    }
}
