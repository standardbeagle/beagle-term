using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

/// <summary>
/// The sign-ins under way on this host (model: tests/Statewalk/models/checked/claude-account-switch.kdl). A folder holds one
/// sign-in, so it takes one login at a time, whoever asks: a second window asking for the same account joins it, one asking
/// for another is refused as busy. A login belongs to the daemon and not to the client that started it: a reloaded window
/// finds it in <c>claudeacct.state</c>. How it ended is decided by <see cref="ClaudeAccountRules.Decide"/>.
/// </summary>
internal sealed class ClaudeLogins : IDisposable
{
    /// <summary>How long a page may wait for its Authorize.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);
    private const int MaxKept = 64;

    private sealed class Login(string id, ClaudeFolder folder, string? email)
    {
        public string Id { get; } = id;
        public ClaudeFolder Folder { get; } = folder;
        public string? Email { get; } = email;
        public CancellationTokenSource Cancel { get; } = new();
        public TaskCompletionSource<ClaudeLoginResponse> Link { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ClaudeLoginResult> Done { get; set; } = null!;
    }

    private readonly IClaudeCli _cli;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly List<Login> _logins = [];

    public ClaudeLogins(IClaudeCli cli, TimeProvider? time = null) => (_cli, _time) = (cli, time ?? TimeProvider.System);

    /// <summary>A folder's sign-in may have changed; how the login ended says whether it did.</summary>
    public Action<ClaudeFolder, ClaudeLoginResult>? Ended { get; set; }

    /// <summary>The login under way in a folder, or null.</summary>
    public string? ActiveIn(string dir)
    {
        lock (_lock) return _logins.FirstOrDefault(l => ClaudeHost.Paths.Equals(l.Folder.Dir, dir) && !l.Done.IsCompleted)?.Id;
    }

    /// <summary>Starts a login, or joins the one under way for the same account. Throws <see cref="ClaudeLoginRefused"/>.</summary>
    /// <param name="email">Null: the folder only needs a sign-in, whoever's, so any that is under way will do.</param>
    public async Task<ClaudeLoginResponse> StartAsync(ClaudeFolder folder, string? email, CancellationToken ct)
    {
        Login login;
        var joined = false;
        lock (_lock)
        {
            if (_logins.FirstOrDefault(l => ClaudeHost.Paths.Equals(l.Folder.Dir, folder.Dir) && !l.Done.IsCompleted) is { } active)
            {
                if (email is not null && !ClaudeAccountRules.SameAccount(active.Email, email)) throw new ClaudeLoginRefused("busy");
                (login, joined) = (active, true);
            }
            else
            {
                login = new Login(Guid.NewGuid().ToString("N"), folder, email);
                login.Done = Task.Run(() => RunAsync(login), CancellationToken.None);
                _logins.Add(login);
                if (_logins.Count > MaxKept && _logins.FirstOrDefault(l => l.Done.IsCompleted) is { } old) _logins.Remove(old);
            }
        }
        var link = await login.Link.Task.WaitAsync(ct).ConfigureAwait(false);
        return joined ? link with { Joined = true } : link;
    }

    /// <summary>How the login ended, once it has; null for one this daemon does not know.</summary>
    public async Task<ClaudeLoginResult?> WaitAsync(string id, CancellationToken ct) =>
        Find(id) is { } login ? await login.Done.WaitAsync(ct).ConfigureAwait(false) : null;

    public bool Cancel(string id)
    {
        if (Find(id) is not { } login || login.Done.IsCompleted) return false;
        login.Cancel.Cancel();
        return true;
    }

    private Login? Find(string id)
    {
        lock (_lock) return _logins.FirstOrDefault(l => l.Id == id);
    }

    private async Task<ClaudeLoginResult> RunAsync(Login login)
    {
        var refused = "failed";
        var finished = false;
        var timedOut = false;
        var before = ClaudeWho.Unread;
        try
        {
            using var late = new CancellationTokenSource(Patience, _time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(login.Cancel.Token, late.Token);
            before = await _cli.WhoAsync(login.Folder, stop.Token).ConfigureAwait(false);
            using var process = _cli.StartLogin(login.Folder, login.Email);
            try
            {
                var link = await process.LinkAsync(stop.Token).ConfigureAwait(false);
                if (ClaudeSignInLink.CallbackPort(link) is { } port)
                {
                    login.Link.TrySetResult(new ClaudeLoginResponse(login.Id, link!, port, Email: login.Email ?? before.Email));
                    finished = await process.ExitAsync(stop.Token).ConfigureAwait(false) == 0;
                }
                else refused = "no-link";
            }
            finally
            {
                timedOut = late.IsCancellationRequested;
                process.Kill();
            }
        }
        catch (OperationCanceledException) { }
        catch (ClaudeLoginRefused ex) { refused = ex.Reason; }
        catch (Exception ex) { ServerLog.Log($"claude login failed: {ex.GetType().Name}"); }

        // Read back once the process is gone, so nothing can change the folder between the reading and the answer.
        ClaudeWho after;
        try { after = await _cli.WhoAsync(login.Folder, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"claude auth status failed: {ex.GetType().Name}"); after = ClaudeWho.Unread; }
        login.Link.TrySetException(new ClaudeLoginRefused(refused));
        _ = login.Link.Task.Exception; // observed: a joined caller may have gone
        var result = ClaudeAccountRules.Decide(login.Email, before, after, finished, login.Cancel.IsCancellationRequested, timedOut);
        ServerLog.Log($"claude login {login.Id[..8]}: {result.Outcome}");
        Ended?.Invoke(login.Folder, result);
        return result;
    }

    public void Dispose()
    {
        lock (_lock)
            foreach (var l in _logins) l.Cancel.Cancel();
    }
}
