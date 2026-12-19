using BeagleTerm.Acp;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// An ACP chat on another of the user's devices (docs/design/web-client/DESIGN.md, "Agent chats"): the paired phone,
/// through the web host, sees the chats a window holds and takes part in them as the user — without taking them.
///
/// <list type="bullet">
/// <item><c>acp.watch {sessionId}</c> → the attach sequence without the claim (<see cref="AgentSurface.WatchAsync"/>):
/// the conversation so far and then live, as <c>acp.watchEvent</c>. <c>acp.unwatch {watchId}</c> ends one.</item>
/// <item>A WINDOW that watches a chat acts on it as the user: its prompt, Stop, permission answers and settings are not
/// refused because another window holds the chat. Both are the user's windows; holding is about which one renders the
/// chat, never about who may answer it. Any other client is held to <see cref="OwnershipGuard"/> as before.</item>
/// <item>What the holder would otherwise never learn — a prompt another window sent (<c>acp.prompted</c>), a question
/// answered elsewhere (<c>acp.permissionResolved</c>), the chat closed (<c>acp.closed</c>) — is announced to every
/// window showing the chat (<see cref="AgentSurface.Announce"/>).</item>
/// <item><c>acp.create</c> may name, in place of a folder, a project KEY (<c>project</c>, with a registered agent id as
/// <c>command</c>) or the chat it resumes (<c>resumeOf</c>): the daemon picks the folder, the agent and the
/// conversation from its own records, so a device names nothing on the host's filesystem. <c>unheld: true</c> leaves
/// the new chat detached, like a terminal the phone starts.</item>
/// </list>
/// </summary>
internal sealed partial class AcpRpcHandler
{
    /// <summary>Where a project's chat starts (<see cref="Projects.ProjectRegistry.RootOf"/>), by key; once wired.</summary>
    internal Func<string, string?>? ProjectRoot { get; set; }

    private const int MaxKeyChars = 2048;
    private const int MaxPromptIdChars = 128;

    private void RegisterWatch()
    {
        Register("acp.watch", RpcWork.Plumbing, HandleWatch);
        Register("acp.unwatch", RpcWork.Plumbing, HandleUnwatch);
    }

    /// <summary>Watches held now (tests).</summary>
    internal int WatchCountForTest => _surface.WatchCount;

    private async Task HandleWatch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        client.TryDeclareWindow(request);
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Missing required 'sessionId' parameter", ct);
            return;
        }
        var resume = await ProgramResumeStore.WireForAsync(_journal.Store, sessionId, ct);
        await _surface.WatchAsync(client, request, sessionId,
            (v, watchId) => new
            {
                sessionId = v.SessionId,
                // The id every acp.watchEvent of this watch carries, and acp.unwatch names. Named in the result so the
                // caller can match the events before it has read anything else.
                watchId,
                command = v.Summary.Command,
                agent = AgentIdOf(v.Summary.Command),
                exited = v.Summary.Exited,
                recovered = v.Summary.Recovered,
                attached = v.Summary.Attached,
                replayCount = v.Summary.BufferedNotifications,
                droppedNotifications = v.Summary.DroppedNotifications,
            },
            v => AttachedStatement(v, resume), ct);
    }

    private async Task HandleUnwatch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var watchId = request.GetStringParam("watchId");
        var unwatched = !string.IsNullOrEmpty(watchId) && _surface.Unwatch(client.Id, watchId);
        await client.ReplyAsync(request, new { watchId, unwatched }, ct);
    }

    /// <summary>
    /// <see cref="OwnershipGuard.RefuseIfForeignAsync"/>, less the one case this surface adds: a window watching the
    /// chat is the user, and may act on it whichever window holds it.
    /// </summary>
    private Task<bool> RefuseIfForeignAsync(ServerClient client, JsonRpcRequest request, string sessionId, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (client.IsWindow && _surface.IsWatching(client.Id, sessionId)) return Task.FromResult(false);
        return OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), ct);
    }

    /// <summary>The prompt id a sender put on <c>acp.input</c> (so its own composer can recognise the announcement).</summary>
    private static string? PromptIdOf(JsonRpcRequest request) =>
        request.GetStringParam("promptId") is { Length: > 0 and <= MaxPromptIdChars } id && !id.Any(char.IsControl) ? id : null;

    /// <summary>The chat's place as it stands (no git process), for a list; null when there is none.</summary>
    private object? PeekPlace(string? cwd)
    {
        if (Places is not { } places || string.IsNullOrEmpty(cwd)) return null;
        try { return places.Peek(cwd)?.Wire(); }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("acp.list place", ex);
            return null;
        }
    }

    /// <summary>A launch's registered agent id (<c>agy</c>, <c>opencode</c> …), or null for a command the registry does not know.</summary>
    internal static string? AgentIdOf(string? command) => AcpAgentRegistry.Find(command?.Trim().Split(' ', 2)[0])?.Id;

    /// <summary>What <c>acp.create</c> was told to start in place of a folder; <see cref="Refused"/> when it has answered.</summary>
    private readonly record struct StartFrom(bool Refused, string? Cwd, string? Command, string? ResumeAgentSessionId, bool Unheld);

    /// <summary>
    /// Reads <c>project</c> / <c>resumeOf</c> / <c>unheld</c> off an <c>acp.create</c>. Neither named: the request's own
    /// <c>cwd</c> and <c>command</c> stand. A refusal is written here.
    /// </summary>
    private async Task<StartFrom> ResolveStartAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var unheld = request.GetParam("unheld") is { ValueKind: System.Text.Json.JsonValueKind.True };
        var project = request.GetStringParam("project");
        var resumeOf = request.GetStringParam("resumeOf");
        if (project is null && resumeOf is null) return new StartFrom(false, null, null, null, unheld);

        async Task<StartFrom> Refuse(string message, string reason)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);
            return new StartFrom(true, null, null, null, unheld);
        }

        if (project is not null && resumeOf is not null) return await Refuse("Name a project or a chat to resume, not both", "bad-request");
        if (request.GetStringParam("cwd") is not null) return await Refuse("A chat started in a project names no folder", "bad-request");

        if (project is not null)
        {
            if (project.Length > MaxKeyChars || project.Any(char.IsControl)) return await Refuse("Name the project", "bad-request");
            // An agent BY ID: a registered one, never a command line.
            var agent = request.GetStringParam("command");
            if (AcpAgentRegistry.Find(agent) is not { Offered: true } definition || definition.Id != agent?.Trim())
                return await Refuse("Choose one of the agents BeagleTerm knows", "bad-agent");
            if (ProjectRoot?.Invoke(project) is not { } root) return await Refuse("That project has no folder on this host", "no-folder");
            return new StartFrom(false, root, definition.Id, null, unheld);
        }

        if (!_journal.TryGet(resumeOf!, out var entry)
            && !(await _journal.TryRecoverAsync(resumeOf!, ct) && _journal.TryGet(resumeOf!, out entry)))
            return await Refuse(_journal.DescribeMissing(resumeOf!), "not-found");
        var summary = entry.Summarize();
        if (!summary.Exited) return await Refuse("That chat is still running", "running");
        if (string.IsNullOrEmpty(summary.Cwd)) return await Refuse("That chat has no folder to resume in", "no-folder");
        return new StartFrom(false, summary.Cwd, summary.Command, summary.AgentSessionId, unheld);
    }
}
