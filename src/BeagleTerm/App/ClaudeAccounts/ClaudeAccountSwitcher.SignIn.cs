using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;

namespace BeagleTerm.App.ClaudeAccounts;

/// <summary>
/// <c>claude-accounts:signIn {processId, sessionManagerId}</c>: the Sign in button of a <c>/claude</c> chat that is signed out. The chat's
/// host runs Claude Code's own sign-in in the folder the chat runs on; the page opens here, in the profile set for that account when the host
/// still knows it, else in the user's own browser. Answers <c>{outcome, email}</c> once it is over. What the chat does then is its host's to decide,
/// so it goes on also when this window is gone.
/// </summary>
internal sealed partial class ClaudeAccountSwitcher
{
    /// <summary>The host a session manager is on, when it is connected.</summary>
    public Func<string, IClaudeAccountHost?> HostOf { get; init; } = _ => null;

    /// <summary>One press of the button, from before the host is asked: it can be given up at any moment.</summary>
    private sealed class ChatSignIn(string processId)
    {
        public string ProcessId { get; } = processId;
        public TaskCompletionSource GivenUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>The login on the host this press started; null before that, and for one it joined, which is not its to end.</summary>
        public volatile Func<Task>? EndLogin;
    }

    private readonly ConcurrentDictionary<ChatSignIn, byte> _chatSignIns = new();

    private void RegisterSignIn(Action<string, Func<JsonElement, Task>> register)
    {
        On("claude-accounts:signIn", async p =>
        {
            var result = await SignInAsync(Needed(p, "sessionManagerId"), Needed(p, "processId")).ConfigureAwait(false);
            return new() { ["outcome"] = result.Outcome, ["email"] = result.Email };
        });
        On("claude-accounts:signInCancel", async p =>
        {
            var processId = Needed(p, "processId");
            var mine = _chatSignIns.Keys.Where(s => s.ProcessId == processId).ToList();
            foreach (var signIn in mine) signIn.GivenUp.TrySetResult();
            foreach (var signIn in mine)
                if (signIn.EndLogin is { } end) await end().ConfigureAwait(false);
            return new() { ["cancelled"] = mine.Count > 0 };
        });

        static string Needed(JsonElement p, string name) => Text(p, name) is { Length: > 0 } s ? s : throw new ClaudeAccountsException("The request is not valid");

        void On(string type, Func<JsonElement, Task<Dictionary<string, object?>>> act) => register(type, async payload =>
        {
            await HandlerYield.OffReadThread();
            var ids = RequestIds.From(payload);
            try { _sender.Reply(type, ids, await act(payload).ConfigureAwait(false)); }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[ClaudeAccounts] {type} failed: {ex.GetType().Name}");
                _sender.ReplyError(type, ids, ErrorSanitizer.ForClient(ex));
            }
        });
    }

    private async Task<ClaudeLoginResult> SignInAsync(string sessionManagerId, string processId)
    {
        var host = HostOf(sessionManagerId) ?? throw new ClaudeAccountsException("The chat's host is not connected");
        var signIn = new ChatSignIn(processId);
        _chatSignIns[signIn] = 0;
        try { return await SignInAsync(signIn, host, sessionManagerId).ConfigureAwait(false); }
        finally { _chatSignIns.TryRemove(signIn, out _); }
    }

    private static readonly ClaudeLoginResult GivenUp = new(ClaudeLoginOutcomes.Abandoned, null);

    private async Task<ClaudeLoginResult> SignInAsync(ChatSignIn signIn, IClaudeAccountHost host, string sessionManagerId)
    {
        var asking = host.ChatLoginAsync(signIn.ProcessId, _stop.Token);
        if (await Task.WhenAny(asking, signIn.GivenUp.Task).ConfigureAwait(false) != asking)
        {
            // Its page is on the way still: the login ends as soon as it has a name, and nothing is opened.
            _ = Quietly(async () => await LeaveAsync(await asking.ConfigureAwait(false)).ConfigureAwait(false));
            return GivenUp;
        }
        var login = await asking.ConfigureAwait(false);
        Task LeaveAsync(ClaudeLoginResponse l) => l.Joined ? Task.CompletedTask : host.LoginCancelAsync(l.LoginId, _stop.Token);
        var holder = new object();
        var held = false;
        try
        {
            // The host checked it too, but it is opened here, where the user is signed in.
            if (ClaudeSignInLink.CallbackPort(login.Url) != login.Port)
                throw new ClaudeAccountsException("The host sent something other than Claude's sign-in page, so it was not opened");
            var why = host.HoldPort(login.Port, holder);
            held = why is null;
            // One that another window started has its port there, on this computer or that window's.
            if (!held && !login.Joined) throw new ClaudeAccountsException(why + ". Try again: it will be another port.");
            if (!login.Joined) signIn.EndLogin = () => LeaveAsync(login);
            if (signIn.GivenUp.Task.IsCompleted) throw new OperationCanceledException();
            OpenSignIn(login);
        }
        catch (Exception ex)
        {
            if (held) host.ReleasePort(login.Port, holder);
            await Quietly(() => LeaveAsync(login)).ConfigureAwait(false);
            if (ex is OperationCanceledException && signIn.GivenUp.Task.IsCompleted) return GivenUp;
            throw;
        }
        try
        {
            var ending = ChatLoginEndAsync(host, sessionManagerId, login.LoginId);
            // One it joined goes on for the window that started it.
            if (login.Joined && await Task.WhenAny(ending, signIn.GivenUp.Task).ConfigureAwait(false) != ending) return GivenUp;
            return await ending.ConfigureAwait(false);
        }
        finally
        {
            if (held) host.ReleasePort(login.Port, holder);
        }
    }

    private void OpenSignIn(ClaudeLoginResponse login)
    {
        ClaudeAccountSetting? to;
        lock (_lock) to = login.Email is { Length: <= 254 } email ? ClaudeAccountCard.SettingOf(_settings.Accounts, email) : null;
        if (to is { HasProfile: true } && _browsers.Installed().FirstOrDefault(b => b.Id == to.Browser) is { } browser)
        {
            OpenIn(browser, to.Profile!, login.Url);
            return;
        }
        try { _browsers.OpenDefault(login.Url); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ClaudeAccounts] the browser did not open: {ex.GetType().Name}");
            throw new ClaudeAccountsException("Your browser could not be opened");
        }
    }

    /// <summary>How it ended. A connection that drops meanwhile proves nothing: the login is the host's, which is asked again when it is back.</summary>
    private async Task<ClaudeLoginResult> ChatLoginEndAsync(IClaudeAccountHost host, string sessionManagerId, string loginId)
    {
        var until = _time.GetUtcNow() + TimeSpan.FromMinutes(12);
        while (true)
        {
            try
            {
                var r = await host.LoginWaitAsync(loginId, _stop.Token).ConfigureAwait(false);
                return new(r.Outcome is ClaudeLoginOutcomes.Verified or ClaudeLoginOutcomes.WrongAccount or ClaudeLoginOutcomes.Abandoned or ClaudeLoginOutcomes.TimedOut
                    ? r.Outcome : ClaudeLoginOutcomes.Failed, r.Email is { Length: <= 254 } ? r.Email : null);
            }
            catch (Exception ex) when (ex is not ClaudeAccountsException && !_stop.IsCancellationRequested && _time.GetUtcNow() < until)
            {
                DiagnosticLog.Log($"[ClaudeAccounts] waiting on {host.Key}: {ex.GetType().Name}");
            }
            await Task.Delay(RetryEvery, _time, _stop.Token).ConfigureAwait(false);
            host = HostOf(sessionManagerId) ?? host;
        }
    }
}
