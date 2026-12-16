using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>window.*</c> — drive the BeagleTerm window's overlays and panels (editors, viewers, widget
/// panels, agent chats, the dock, browser panels) from ANY host's terminal, through that host's
/// daemon. The window is the only thing that can open an editor, so the daemon hands the request to
/// ONE attached window as <c>window.callRequested</c> and returns what it answers through
/// <c>window.callResult</c> — the same round trip as <c>desktop.forward</c>, through the same
/// mechanism (<see cref="WindowRequests"/>), with its own pending set and cap.
///
/// <para>
/// <b>Who is asking is the token's answer, never the caller's claim.</b> The window opens things
/// "beside the caller" by default, so the caller's process id steers it. It is the process the
/// request's <c>callerToken</c> proves (<see cref="CallerIdentity"/>), or null — an <c>as</c> /
/// <c>processId</c> the client names is never forwarded. A call without a token is still allowed (a
/// script on this host, the user's own shell outside BeagleTerm); it just has no default target.
/// </para>
///
/// <para>
/// <b>Errors are fixed text.</b> A failure carries <c>data.reason</c> from <see cref="WindowCallContract.Reasons"/>, and
/// the message is that reason's text. A window's free text never crosses: only a reason from the set
/// (anything else is <c>failed</c>) and, for <c>invalid</c> / <c>failed</c>, a <c>detail</c> of at
/// most <see cref="WindowCallContract.MaxDetailChars"/> printable characters.
/// </para>
/// </summary>
internal sealed class WindowCallRpcHandler : RpcHandlerBase
{
    internal const int MaxPending = 32;
    internal const int MaxIdChars = 128;
    /// <summary>An <c>editor write</c> carries a whole buffer; the editor itself is bounded far below the frame cap.</summary>
    internal const int MaxArgsBytes = 4 * 1024 * 1024;
    /// <summary>An <c>editor read</c> answers with a whole buffer.</summary>
    internal const int MaxResultBytes = 8 * 1024 * 1024;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(120);

    private readonly DesktopChangeFeed _feed;
    private readonly WindowRequests _calls;

    /// <summary>
    /// The client id of the window holding a process, or null. The caller's window is preferred, so
    /// "open it beside me" lands in the window that shows the caller.
    /// </summary>
    internal Func<string, string?>? HolderOf { get; set; }

    /// <summary>
    /// The project key a live process works in, or null — the scope a browser panel is reused in
    /// (<see cref="BrowserPanelReuse"/>). Wired to the process handler; unwired, a terminal is its own scope.
    /// </summary>
    internal Func<string, string?>? ProjectOf { get; set; }

    /// <summary>This daemon's host as the browser reuse key knows it (<see cref="BrowserPanelReuse.HostIdentity"/>); tests pin it.</summary>
    internal string HostIdentity { get; set; } = BrowserPanelReuse.HostIdentity();

    /// <summary>Calls waiting on a window (tests).</summary>
    internal int PendingCount => _calls.PendingCount;

    public WindowCallRpcHandler(DesktopChangeFeed feed)
    {
        _feed = feed;
        _calls = new WindowRequests(feed, MaxPending);
        Register("window.call", RpcWork.Plumbing, HandleCall);
        Register("window.callResult", RpcWork.Plumbing, HandleCallResult);
    }

    /// <summary>A window that disconnects fails the calls it was handed (<c>window-gone</c>).</summary>
    public void CleanupClient(string clientId) => _calls.ForgetWindow(clientId);

    private static Task FailAsync(ServerClient client, JsonRpcRequest request, string reason, string? detail, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, WindowCallContract.Reasons[reason],
            detail is null ? new { reason } : new { reason, detail }, ct);

    internal static TimeSpan TimeoutFor(JsonElement? timeoutMs)
    {
        if (timeoutMs is not { ValueKind: JsonValueKind.Number } t || !t.TryGetDouble(out var ms) || double.IsNaN(ms))
            return DefaultTimeout;
        var asked = TimeSpan.FromMilliseconds(Math.Clamp(ms, MinTimeout.TotalMilliseconds, MaxTimeout.TotalMilliseconds));
        return asked;
    }

    /// <summary>
    /// <c>window.call {domain, cmd, args?, callerToken?, timeoutMs?}</c> → whatever the window
    /// answered as <c>result</c>, verbatim; or an error whose <c>data</c> is <c>{reason, detail?}</c>.
    /// </summary>
    private async Task HandleCall(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var domain = request.GetStringParam("domain");
        if (domain is null || !WindowCallContract.Domains.Contains(domain))
        {
            await FailAsync(client, request, "unsupported", null, ct);
            return;
        }
        var cmd = request.GetStringParam("cmd");
        if (!WindowCallContract.IsCommandWord(cmd))
        {
            await FailAsync(client, request, "invalid", "Invalid 'cmd'", ct);
            return;
        }
        JsonElement? args = request.GetParam("args") switch
        {
            null or { ValueKind: JsonValueKind.Null } => null,
            { ValueKind: JsonValueKind.Object } o => o.Clone(),
            _ => default(JsonElement),
        };
        if (args is { ValueKind: JsonValueKind.Undefined } || (args is { } a && a.GetRawText().Length > MaxArgsBytes))
        {
            await FailAsync(client, request, "invalid", "Invalid 'args'", ct);
            return;
        }

        // Only the token proves a process; a claimed id is not read at all.
        var callerProcessId = CallerIdentity.Of(client, request).ProcessId;
        var timeout = TimeoutFor(request.GetParam("timeoutMs"));
        if (!_feed.HasWindow)
        {
            await FailAsync(client, request, "no-window", null, ct);
            return;
        }

        var prefer = callerProcessId is { } pid ? HolderOf?.Invoke(pid) : null;

        // A chat's permission level is decided here, where the caller is proved (ChatOpenPermission).
        if (domain == "chat" && cmd == "open")
        {
            client.TryDeclareWindow(request);
            var (prepared, refused) = await ChatOpenPermission.PrepareAsync(args, client.IsWindow, callerProcessId,
                prefer is not null && client.Callers?.Consent is { } consent
                    ? (process, agent) =>
                    {
                        var (title, detail) = ChatOpenPermission.Question(client.Callers.NameOf?.Invoke(process), agent);
                        return consent.AskOnceAsync(client.Id, process, "open an Allow all chat from", title, detail, ct);
                    }
                    : null).ConfigureAwait(false);
            if (refused is not null) { await FailAsync(client, request, refused.Reason, refused.Detail, ct); return; }
            args = prepared;
        }

        // Which panel a browser open goes to, and beside whom, is decided here (BrowserPanelReuse); the
        // window renders it.
        BrowserPanelReuse.Decision? reuse = null;
        if (domain == "browser" && cmd == "open")
        {
            var url = args is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
                ? u.GetString() : null;
            bool? asked = args is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("reuse", out var re)
                && re.ValueKind is JsonValueKind.True or JsonValueKind.False ? re.GetBoolean() : null;
            var project = callerProcessId is { } cp ? ProjectOf?.Invoke(cp) : null;
            reuse = BrowserPanelReuse.Decide(url, callerProcessId, project, asked, HostIdentity);
            args = BrowserPanelReuse.Apply(args, reuse, callerProcessId);
        }

        var answer = await _calls.SendAsync("window.callRequested", callId => new
        {
            callId, domain, cmd, args, callerProcessId,
            // Not in the call's params on the window side's contract, but it lets the window's own
            // round trip give up when this one does rather than at a deadline of its own choosing.
            timeoutMs = (long)timeout.TotalMilliseconds,
        }, timeout, prefer, ct).ConfigureAwait(false);

        if (answer is null) { await FailAsync(client, request, "no-window", null, ct); return; }
        if (!answer.Ok)
        {
            var reason = WindowCallContract.ReasonOrFailed(answer.Reason);
            await FailAsync(client, request, reason, WindowCallContract.ScrubDetail(reason, answer.Detail), ct);
            return;
        }
        await client.ReplyAsync(request, reuse is null ? answer.Result : BrowserPanelReuse.WithNote(answer.Result, reuse), ct);
    }

    /// <summary>
    /// A window call this daemon makes itself, for a caller whose identity it has already proved
    /// (<c>http.request</c> opening its panel beside the calling terminal): the same round trip, cap and
    /// "the caller's window first" rule as <c>window.call</c>. Never null: no window is <c>no-window</c>.
    /// </summary>
    internal async Task<WindowRequests.Answer> CallForAsync(string domain, string cmd, object args, string? callerProcessId,
        CancellationToken ct)
    {
        if (!_feed.HasWindow) return new WindowRequests.Answer(false, null, "no-window");
        var prefer = callerProcessId is { } pid ? HolderOf?.Invoke(pid) : null;
        var answer = await _calls.SendAsync("window.callRequested", callId => new
        {
            callId, domain, cmd, args, callerProcessId,
            timeoutMs = (long)DefaultTimeout.TotalMilliseconds,
        }, DefaultTimeout, prefer, ct).ConfigureAwait(false);
        return answer ?? new WindowRequests.Answer(false, null, "no-window");
    }

    /// <summary>
    /// A window call addressed to one window when it can take it (<paramref name="preferWindow"/>, else
    /// the caller's window, else the newest), with its own deadline. The answer names the window that
    /// took it (<see cref="WindowRequests.Answer.Window"/>), so a caller that must keep talking to that
    /// one window — <c>browser.watch</c> renewing its lease — can tell when another answered instead.
    /// </summary>
    internal async Task<WindowRequests.Answer> CallWindowAsync(string domain, string cmd, object args, string? preferWindow,
        string? callerProcessId, TimeSpan timeout, CancellationToken ct)
    {
        if (!_feed.HasWindow) return new WindowRequests.Answer(false, null, "no-window");
        var prefer = preferWindow ?? (callerProcessId is { } pid ? HolderOf?.Invoke(pid) : null);
        var answer = await _calls.SendAsync("window.callRequested", callId => new
        {
            callId, domain, cmd, args, callerProcessId,
            timeoutMs = (long)timeout.TotalMilliseconds,
        }, timeout, prefer, ct).ConfigureAwait(false);
        return answer ?? new WindowRequests.Answer(false, null, "no-window");
    }

    /// <summary>Whether <paramref name="clientId"/> is a subscribed LOCAL window (<c>desktop.subscribe {window: true}</c>, not remote).</summary>
    internal bool IsLocalWindow(string clientId) => _feed.IsLocalWindow(clientId);

    /// <summary>
    /// <c>window.callResult {callId, ok, result?, reason?, detail?}</c> → <c>{settled}</c>. Only the
    /// window the call was handed to settles it. A reason outside the set, or a result over the cap,
    /// settles it as <c>failed</c> rather than leaving the caller to its deadline.
    /// </summary>
    private async Task HandleCallResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var callId = request.GetStringParam("callId");
        if (string.IsNullOrEmpty(callId) || callId.Length > MaxIdChars)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Invalid call result", ct);
            return;
        }
        var ok = request.GetParam("ok") is { ValueKind: JsonValueKind.True };
        var result = request.GetParam("result");
        var reason = request.GetStringParam("reason");
        var detail = request.GetStringParam("detail");
        if (detail is { Length: > WindowCallContract.MaxDetailChars }) detail = detail[..WindowCallContract.MaxDetailChars];

        WindowRequests.Answer answer;
        if (ok && result is { } re && re.GetRawText().Length > MaxResultBytes)
            answer = new WindowRequests.Answer(false, null, "failed", Detail: "The window's answer was too large");
        else if (ok)
            answer = new WindowRequests.Answer(true, result?.Clone(), null);
        else
        {
            var known = WindowCallContract.ReasonOrFailed(reason);
            answer = new WindowRequests.Answer(false, null, known, Detail: known == reason ? detail : null);
        }
        var settled = _calls.Complete(client.Id, callId, answer);
        if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { settled }, ct);
    }
}
