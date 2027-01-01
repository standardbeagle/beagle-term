using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

/// <summary>
/// <c>claudeacct.*</c> (docs/features/claude-accounts.md): the host's half of switching Claude accounts. It says which
/// account each config folder is signed in to and what runs there, runs Claude Code's own sign-in in a folder and reads back
/// who it is, and resumes sessions the user names. Which account is low, which is next and in which browser profile the page
/// opens are the window backend's: only it sees every host and the browser.
///
/// <para>A sign-in replaces a folder's account and opens a page on the user's desktop, and the rest says whose accounts are where,
/// so all of it is their local window's; an agent cannot ask, whatever its token. A folder is one this host lists, never a path as sent.</para>
/// </summary>
internal sealed class ClaudeAccountsRpcHandler : CapabilityHandler, IDisposable
{
    private static IReadOnlyDictionary<string, string> Reasons => ClaudeAccountReasons.Words;

    internal static readonly TimeSpan WhoAge = TimeSpan.FromMinutes(5);
    internal const int MaxResume = 32;
    internal const string ResumeText = "continue";

    private readonly IClaudeCli _cli;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (ClaudeWho Who, DateTimeOffset At)> _who = new(StringComparer.Ordinal);

    public override string CapabilityId => CapabilityIds.ClaudeAccounts;

    /// <summary>This daemon's live terminals; wired by the session server.</summary>
    public Func<IReadOnlyCollection<ClaudeTerminal>> Terminals { get; init; } = () => [];
    /// <summary>The host's processes: as they are now when asked with true, else the daemon's shared list, up to a second old.</summary>
    public Func<bool, IReadOnlyList<AgentProcessDetector.ProcInfo>> Processes { get; init; } =
        fresh => fresh ? AgentProcessDetector.FreshSnapshot() : AgentProcessDetector.SharedSnapshot();
    public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary>The config folder a process runs on; its environment is read for that one name.</summary>
    public Func<int, string>? ConfigDirOf { get; init; }
    /// <summary>Types the resume line into a terminal; null when it went in, else why not.</summary>
    public Func<string, string, CancellationToken, Task<string?>>? Type { get; init; }
    /// <summary>Posts (title, body, button) or takes back (null) the host's notice.</summary>
    public Action<(string Title, string Body, string Button)?>? Notice { get; init; }

    /// <summary>The config folder a <c>/claude</c> chat of this daemon runs on; null for any other process.</summary>
    public Func<string, string?> ChatFolder { get; init; } = _ => null;
    /// <summary>A sign-in ended with somebody signed in to this folder.</summary>
    public Action<string>? SignedIn { get; init; }

    internal ClaudeLogins Logins { get; }

    public ClaudeAccountsRpcHandler(IClaudeCli? cli = null, TimeProvider? time = null)
    {
        _cli = cli ?? new ClaudeCli();
        _time = time ?? TimeProvider.System;
        Logins = new ClaudeLogins(_cli, _time) 
        {
            Ended = (f, result) =>
            {
                _who.TryRemove(f.Dir, out _);
                // Somebody is signed in there now, whoever was asked for.
                if (result.Outcome is ClaudeLoginOutcomes.Verified or ClaudeLoginOutcomes.WrongAccount) SignedIn?.Invoke(f.Dir);
            },
        };
        Register(ClaudeAccountMethods.State, RpcWork.Plumbing, HandleState);
        Register(ClaudeAccountMethods.Usage, RpcWork.Plumbing, HandleUsage);
        Register(ClaudeAccountMethods.Login, RpcWork.NewWork, HandleLogin);
        Register(ClaudeAccountMethods.LoginWait, RpcWork.Plumbing, HandleLoginWait);
        Register(ClaudeAccountMethods.LoginCancel, RpcWork.Plumbing, HandleLoginCancel);
        Register(ClaudeAccountMethods.Resume, RpcWork.Plumbing, HandleResume);
        Register(ClaudeAccountMethods.Announce, RpcWork.Plumbing, HandleAnnounce);
    }

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string reason, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, Reasons[reason], new { reason }, ct);

    private static async Task<bool> LocalWindow(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (client.IsLocalWindow) return true;
        await Refuse(client, request, "window-only", ct);
        return false;
    }

    private (List<ClaudeFolder> Folders, List<ClaudeRunning> Running) Look(bool fresh = false)
    {
        var running = ClaudeHost.Sessions(Processes(fresh), Terminals(),
            pid => RepoPaths.RealPath((ConfigDirOf ?? (p => ClaudeTerminalToChat.ConfigDirOf(ClaudeTerminalToChat.EnvironmentOf(p), Home)))(pid)));
        return (ClaudeHost.Folders(Home, running.Select(r => r.Dir)), running);
    }

    private async Task<ClaudeWho> WhoAsync(ClaudeFolder folder, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_who.TryGetValue(folder.Dir, out var known) && now - known.At < WhoAge) return known.Who;
        // Not asked during a sign-in: the folder is about to change, and the login reads it back itself.
        if (Logins.ActiveIn(folder.Dir) is not null) return known.Who ?? ClaudeWho.Unread;
        var who = await _cli.WhoAsync(folder, ct).ConfigureAwait(false);
        if (who.Read) _who[folder.Dir] = (who, now);
        return who;
    }

    private async Task HandleState(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        try
        {
            var state = await StateAsync(request.GetParam("fresh") is { ValueKind: JsonValueKind.True }, ct).ConfigureAwait(false);
            await client.ReplyAsync(request, state, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ClaudeAccountMethods.State, ex, ct);
        }
    }

    /// <summary>The folders, who is signed in to each and what runs there. <paramref name="fresh"/>: read now, not remembered.</summary>
    internal async Task<ClaudeAccountStateResponse> StateAsync(bool fresh, CancellationToken ct)
    {
        if (fresh) _who.Clear();
        var installed = _cli.Installed;
        var (folders, running) = await Task.Run(() => Look(fresh), ct).ConfigureAwait(false);
        var rows = await Task.WhenAll(folders.Select(async f =>
        {
            var who = installed ? await WhoAsync(f, ct).ConfigureAwait(false) : ClaudeWho.Unread;
            return new ClaudeAccountFolder(f.Dir, f.Name, f.IsDefault, who.Email,
                [.. running.Where(r => ClaudeHost.Paths.Equals(r.Dir, f.Dir)).Select(r => r.Session)], Logins.ActiveIn(f.Dir),
                who.Read ? null : "Claude Code could not say who is signed in");
        })).ConfigureAwait(false);
        return new ClaudeAccountStateResponse(installed, rows);
    }

    private async Task HandleUsage(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        await client.ReplyAsync(request, ClaudeAccountRules.ParseUsage(await _cli.UsageAsync(ct).ConfigureAwait(false)), ct);
    }

    private async Task HandleLogin(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        if (request.GetStringParam("processId") is { } chat)
        {
            // The chat's own folder, looked up here: the window names a chat, never a folder.
            if (ChatFolder(chat) is not { } at) { await Refuse(client, request, "unknown-chat", ct); return; }
            var real = RepoPaths.RealPath(at);
            await LoginIn(ClaudeHost.Folders(Home, [real]).First(f => ClaudeHost.Paths.Equals(f.Dir, real)) with { NamedAs = at }, null);
            return;
        }
        var email = request.GetStringParam("email");
        if (!ClaudeAccountRules.IsEmail(email)) { await Refuse(client, request, "bad-request", ct); return; }
        var dir = request.GetStringParam("dir");
        var folder = (await Task.Run(() => Look(), ct).ConfigureAwait(false)).Folders.FirstOrDefault(f => ClaudeHost.Paths.Equals(f.Dir, dir));
        if (folder is null) { await Refuse(client, request, "unknown-folder", ct); return; }
        await LoginIn(folder, email);

        async Task LoginIn(ClaudeFolder at, string? who)
        {
            try { await client.ReplyAsync(request, await Logins.StartAsync(at, who, ct).ConfigureAwait(false), ct); }
            catch (ClaudeLoginRefused ex) { await Refuse(client, request, Reasons.ContainsKey(ex.Reason) ? ex.Reason : "failed", ct); }
        }
    }

    private async Task HandleLoginWait(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        var result = await Logins.WaitAsync(request.GetStringParam("loginId") ?? "", ct).ConfigureAwait(false);
        if (result is null) await Refuse(client, request, "unknown-login", ct);
        else await client.ReplyAsync(request, result, ct);
    }

    private async Task HandleLoginCancel(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        await client.ReplyAsync(request, new { cancelled = Logins.Cancel(request.GetStringParam("loginId") ?? "") }, ct);
    }

    /// <summary><c>claudeacct.resume {processIds}</c>: types the resume line, only into a session that still says it stopped on a limit.</summary>
    private async Task HandleResume(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        if (request.GetParam("processIds") is not { ValueKind: JsonValueKind.Array } ids || ids.GetArrayLength() is 0 or > MaxResume)
        {
            await Refuse(client, request, "bad-request", ct);
            return;
        }
        var results = new List<ClaudeResumeResult>();
        foreach (var id in ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Distinct(StringComparer.Ordinal))
        {
            var terminal = Terminals().FirstOrDefault(t => t.ProcessId == id);
            var why = terminal is null ? "gone" : !terminal.StoppedOnLimit() ? "not-stopped"
                : Type is null ? "no-terminal" : await Type(id, ResumeText, ct).ConfigureAwait(false);
            results.Add(new(id, why is null, why));
        }
        await client.ReplyAsync(request, new { results }, ct);
    }

    private async Task HandleAnnounce(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!await LocalWindow(client, request, ct)) return;
        var (title, body, button) = (request.GetStringParam("title"), request.GetStringParam("body"), request.GetStringParam("button"));
        if (title is null) Notice?.Invoke(null);
        else if (title.Length > 200 || body is not { Length: <= 4000 } || button is not { Length: > 0 and <= 120 })
        {
            await Refuse(client, request, "bad-request", ct);
            return;
        }
        else Notice?.Invoke((title, body, button));
        await client.ReplyAsync(request, new { ok = true }, ct);
    }

    public void Dispose() => Logins.Dispose();
}
