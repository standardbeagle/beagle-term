using System.Collections.Concurrent;
using System.Security.Cryptography;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The per-process secret a terminal proves which process it is with (AGENTS.md, "Caller identity").
///
/// <para>
/// Every process this daemon spawns finds an unguessable token in <see cref="EnvVar"/>, beside
/// <c>BEAGLE_PROCESS_ID</c>. <c>beaglectl</c> sends it as <see cref="Param"/> on the requests where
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
internal static class ProcessTokens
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

    /// <summary>Forgets a process's token. Called when the process leaves the index.</summary>
    public static void Revoke(string processId)
    {
        if (s_tokenByProcess.TryRemove(processId, out var token)) s_processByToken.TryRemove(token, out _);
    }

    /// <summary>What an issued token is shown as where a screen is streamed out (<see cref="Redact"/>).</summary>
    public const string Placeholder = "[beagle-process-token]";

    /// <summary>
    /// <paramref name="text"/> with every live token replaced by <see cref="Placeholder"/>. A screen can
    /// hold one — a program that prints its environment shows <see cref="EnvVar"/> — and a watcher
    /// (<c>process.watch</c>) streams screens to another client: that must not hand one terminal's
    /// identity to another. A token is a 43-character run, so a shorter line cannot hold one.
    /// </summary>
    public static string Redact(string text)
    {
        if (text.Length < 43 || s_processByToken.IsEmpty) return text;
        foreach (var token in s_processByToken.Keys)
            if (text.Contains(token, StringComparison.Ordinal)) text = text.Replace(token, Placeholder, StringComparison.Ordinal);
        return text;
    }

    /// <summary>Test seam: how many tokens are live.</summary>
    internal static int Count => s_tokenByProcess.Count;

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Who sent a request, as the daemon knows it: the process its token proves, and whether it is a window.</summary>
internal readonly record struct Caller(string? ProcessId, bool IsWindow);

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
        return new Caller(processId, client.IsWindow);
    }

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
        if (caller.IsWindow && !string.IsNullOrEmpty(claimed) && resolve(claimed) is { } chosen) return (chosen, null);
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
    public UserConsent? Consent { get; set; }

    /// <summary>A live process's display name (pane title, else program), for a consent question.</summary>
    public Func<string, string?>? NameOf { get; set; }

    public ServerClient? Find(string? clientId) =>
        clientId is not null && clients.TryGetValue(clientId, out var c) ? c : null;

    /// <summary>Whether <paramref name="clientId"/> is a connected window — the user.</summary>
    public bool IsWindow(string? clientId) => Find(clientId)?.IsWindow == true;
}
