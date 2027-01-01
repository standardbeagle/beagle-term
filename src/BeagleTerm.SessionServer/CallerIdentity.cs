using System.Collections.Concurrent;
using System.Security.Cryptography;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The per-process secret a terminal proves which process it is with (AGENTS.md, "Caller identity").
///
/// <para>
/// Every process this daemon spawns finds an unguessable token in <see cref="EnvVar"/>, beside
/// <c>BEAGLE_PROCESS_ID</c>. <c>bctl</c> sends it as <see cref="Param"/> on the requests where
/// identity matters, and the daemon maps it back to the process. The process id itself is not a
/// credential — it is printed by <c>msg list</c>, <c>term list</c> and every directory — so an
/// <c>as</c>/<c>from</c>/<c>caller</c> the client names is only ever checked AGAINST the token,
/// never believed on its own. A client that sends no token acts as no process.
/// </para>
/// <para>
/// Treated like the socket key: never logged, never echoed, never part of a reply. It is revoked when
/// the process leaves the daemon's index. Process-wide (static) because process ids are GUIDs and the
/// map is keyed by them, so two in-process test daemons cannot confuse each other's processes: a token
/// another daemon issued resolves to a process this one does not have, which is the same as none.
/// </para>
/// <para>
/// Not a defence against the user's own uid in general: a same-uid process can read another's
/// environment (<c>/proc/&lt;pid&gt;/environ</c>). What it stops is the thing the review found — an
/// agent naming another terminal's id, or pasting a command line, to act as it.
/// </para>
/// </summary>
internal static partial class ProcessTokens
{
    public const string EnvVar = "BEAGLE_PROCESS_TOKEN";
    public const string Param = "callerToken";
    internal const int MaxTokenChars = 128;

    private static readonly ConcurrentDictionary<string, string> s_processByToken = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> s_tokenByProcess = new(StringComparer.Ordinal);

    /// <summary>The token for <paramref name="processId"/>, minted on first use. Idempotent.</summary>
    public static string Issue(string processId)
    {
        var token = s_tokenByProcess.GetOrAdd(processId, _ => NewToken());
        s_processByToken[token] = processId;
        // Before the token is returned, so before any program can print it: output is redacted from
        // the first byte (ProcessTokens.Redaction.cs).
        TrackLive(token);
        return token;
    }

    /// <summary>The process a token was issued to, or null for none, an unknown or a revoked one.</summary>
    public static string? ProcessOf(string? token)
    {
        if (token is not { Length: > 0 and <= MaxTokenChars }) return null;
        return s_processByToken.TryGetValue(token, out var processId) ? processId : null;
    }

    /// <summary>Whether <paramref name="processId"/> was given a token (and so can prove itself to read its mailbox).</summary>
    public static bool IsIssued(string processId) => s_tokenByProcess.ContainsKey(processId);

    /// <summary>The token issued to <paramref name="processId"/>, or null — for a live upgrade's manifest only.</summary>
    internal static string? TokenOf(string processId) => s_tokenByProcess.TryGetValue(processId, out var t) ? t : null;

    /// <summary>The Program Question token issued to <paramref name="processId"/>, or null — for a live upgrade only.</summary>
    internal static string? QuestionTokenOf(string processId) => s_questionTokenByProcess.TryGetValue(processId, out var t) ? t : null;

    /// <summary>
    /// Re-registers tokens another daemon issued (docs/design/live-upgrade.md): the terminal's
    /// environment already carries them, so a program in it must keep proving who it is. A token in
    /// the wrong shape is refused, never trusted.
    /// </summary>
    internal static void Restore(string processId, string? token, string? questionToken)
    {
        if (token is { Length: > 0 and <= MaxTokenChars })
        {
            s_tokenByProcess[processId] = token;
            s_processByToken[token] = processId;
            TrackLive(token);
        }
        if (questionToken is { Length: > 0 and <= MaxTokenChars })
        {
            s_questionTokenByProcess[processId] = questionToken;
            s_processByQuestionToken[questionToken] = processId;
            TrackLive(questionToken);
        }
    }

    /// <summary>Forgets a process's token. Called when the process leaves the index.</summary>
    public static void Revoke(string processId)
    {
        var revoked = false;
        if (s_tokenByProcess.TryRemove(processId, out var token))
        {
            s_processByToken.TryRemove(token, out _);
            revoked = true;
        }
        if (s_questionTokenByProcess.TryRemove(processId, out var question))
        {
            s_processByQuestionToken.TryRemove(question, out _);
            revoked = true;
        }
        if (revoked) UntrackLive();
        Started(processId); // a start that failed: a call held for it is answered as anyone's without a terminal
    }

    // ---- the Program Question token (docs/protocols/program-question.md, Token) ---------------------------

    /// <summary>The variable a terminal's programs find their Program Question / Edit token in.</summary>
    public const string QuestionEnvVar = "PROGRAM_QUESTION_TOKEN";

    private static readonly ConcurrentDictionary<string, string> s_processByQuestionToken = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> s_questionTokenByProcess = new(StringComparer.Ordinal);

    /// <summary>
    /// The terminal's Program Question token, minted on first use: a DIFFERENT secret from <see cref="EnvVar"/>, so a
    /// program handed only the open protocol's token (a script, a tool from another vendor) cannot act as the
    /// terminal on the daemon's own RPC. Same format, so the same redaction hides it; revoked with the process.
    /// </summary>
    public static string IssueQuestion(string processId)
    {
        var token = s_questionTokenByProcess.GetOrAdd(processId, _ => NewToken());
        s_processByQuestionToken[token] = processId;
        TrackLive(token);
        return token;
    }

    /// <summary>The process a Program Question token was issued to; null for none, an unknown or a revoked one.</summary>
    public static string? ProcessOfQuestion(string? token)
    {
        if (token is not { Length: > 0 and <= MaxTokenChars }) return null;
        return s_processByQuestionToken.TryGetValue(token, out var processId) ? processId : null;
    }

    /// <summary>Test seam: how many tokens are live.</summary>
    internal static int Count => s_tokenByProcess.Count;

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Who sent a request, as the daemon knows it: the process its token proves, and whether it is a window.</summary>
internal readonly record struct Caller(string? ProcessId, bool IsWindow, WindowOrigin Origin = WindowOrigin.Local)
{
    /// <summary>The user's local window (<see cref="ServerClient.IsLocalWindow"/>).</summary>
    public bool IsLocalWindow => IsWindow && Origin == WindowOrigin.Local;
}

/// <summary>
/// The daemon's one answer to "who is asking". Handlers ask here; none reads <c>as</c>,
/// <c>from</c> or <c>caller</c> as a fact.
/// </summary>
internal static class CallerIdentity
{
    /// <summary>
    /// The caller of <paramref name="request"/>. A valid token also marks the connection as a
    /// terminal's (<see cref="ServerClient.MarkProcessCaller"/>), which no window is.
    /// </summary>
    public static Caller Of(ServerClient client, JsonRpcRequest request)
    {
        var processId = ProcessTokens.ProcessOf(request.GetStringParam(ProcessTokens.Param));
        if (processId is not null) client.MarkProcessCaller();
        return new Caller(processId, client.IsWindow, client.WindowOrigin);
    }

    /// <summary>
    /// Whether <paramref name="request"/> is a terminal's: it carries a process token, of a terminal that has ended too, or
    /// its connection has shown a live one.
    /// What is for the user's window and never for a program in a terminal asks this.
    /// <para>
    /// False proves nothing: a program of this user that shows no token is not told apart from a window's backend here. What
    /// keeps others out is the owner-only socket.
    /// </para>
    /// </summary>
    public static bool IsTerminal(ServerClient client, JsonRpcRequest request) =>
        Of(client, request).ProcessId is not null || client.IsProcessCaller
        || request.GetStringParam(ProcessTokens.Param) is { Length: > 0 };

    /// <summary>Why <see cref="Self{T}"/> refused.</summary>
    internal sealed record Refusal(string Reason, string Message);

    internal static readonly Refusal NoIdentity = new("no-identity",
        "This client is not a BeagleTerm terminal: run it inside the terminal you mean");
    internal static readonly Refusal NotYou = new("not-you",
        "Refused: that names another terminal; a terminal acts only as itself");

    /// <summary>
    /// The process a request acts as. A terminal is always itself: a claimed <paramref name="claimed"/>
    /// that names another process is refused. A window (the user) may name any live process. Anyone
    /// else — no token, an old client, a token for a process that has gone — acts as nobody.
    /// </summary>
    /// <param name="resolve">Maps a pane id or process id to a live process, or null.</param>
    /// <param name="idOf">The process id of what <paramref name="resolve"/> returned.</param>
    public static (T? Self, Refusal? Refused) Self<T>(Caller caller, string? claimed,
        Func<string, T?> resolve, Func<T, string> idOf) where T : class
    {
        if (caller.ProcessId is { } own && resolve(own) is { } self)
        {
            if (string.IsNullOrEmpty(claimed)) return (self, null);
            return resolve(claimed) is { } named && idOf(named) == idOf(self) ? (self, null) : (null, NotYou);
        }
        // Acting AS a terminal (its mailbox, its surfaces, sending from it) is the desktop window's: a remote
        // window acts as the user, never as one of the user's terminals.
        if (caller.IsLocalWindow && !string.IsNullOrEmpty(claimed) && resolve(claimed) is { } chosen) return (chosen, null);
        return (null, NoIdentity);
    }
}

/// <summary>
/// What a handler can learn about OTHER clients of this daemon: whether one is a window, and a way to
/// ask the user. Set on every registered <see cref="ServerClient"/> (<see cref="ServerClient.Callers"/>).
/// </summary>
internal sealed class CallerDirectory(ConcurrentDictionary<string, ServerClient> clients)
{
    /// <summary>Asks the user in the window; null until the surface store exists.</summary>
    public UserConsent? Consent
    {
        get => _consent;
        set
        {
            _consent = value;
            if (value is not null) value.Waiting = TellWaiting;
        }
    }

    private UserConsent? _consent;

    private void TellWaiting(string clientId, TimeSpan longest)
    {
        if (Find(clientId) is { } asker)
            _ = asker.WriteLineAsync(JsonRpcProtocol.SerializeNotification(UserConsent.WaitingMethod,
                new { seconds = (int)longest.TotalSeconds }), CancellationToken.None);
    }

    /// <summary>A live process's display name (pane title, else program), for a consent question.</summary>
    public Func<string, string?>? NameOf { get; set; }

    public void TellWindows(string line)
    {
        foreach (var client in clients.Values)
            if (client.IsWindow) _ = client.WriteLineAsync(line, CancellationToken.None);
    }

    public ServerClient? Find(string? clientId) =>
        clientId is not null && clients.TryGetValue(clientId, out var c) ? c : null;

    /// <inheritdoc cref="ServerClient.SettleIfClosedAsync(ConcurrentDictionary{string, ServerClient}?, string?, ServerClient, JsonRpcRequest, CancellationToken)"/>
    public Task SettleIfClosedAsync(string? holderId, ServerClient caller, JsonRpcRequest request, CancellationToken ct) =>
        ServerClient.SettleIfClosedAsync(clients, holderId, caller, request, ct);

    /// <summary>Whether <paramref name="clientId"/> is a connected window, or one that is on its way back — the user.</summary>
    public bool IsWindow(string? clientId) =>
        clientId == OwnershipGuard.ReturningWindow || Find(clientId) is { } c && (c.IsWindow || c.IsReturningWindow);
}
