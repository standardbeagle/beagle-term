using BeagleTerm.Acp;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The earlier conversations of an ACP chat's agent (<c>acp.conversations</c>), for the list that opens one again. The agent keeps
/// them and is asked each time; one is opened by the create that names it (<c>resumeAgentSessionId</c>). What this host adds is what
/// only it knows: whether the folder is there, and which chat has the conversation open.
/// </summary>
internal sealed partial class AcpRpcHandler
{
    /// <summary>Conversations that a create chosen from the list is loading.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _openingConversations = new(StringComparer.Ordinal);

    /// <summary>Keeps the conversation for one create. False: a running chat has it, or another create is loading it.</summary>
    private bool ReserveConversation(string conversation)
    {
        if (!_openingConversations.TryAdd(conversation, 0)) return false;
        if (!_journal.List().Any(chat => !chat.Exited && chat.AgentSessionId == conversation)) return true;
        _openingConversations.TryRemove(conversation, out _);
        return false;
    }

    private void RegisterConversations() => Register("acp.conversations", RpcWork.Plumbing, HandleConversations);

    /// <summary>
    /// <c>acp.conversations {sessionId, query?, cursor?}</c> → <c>{sessionId, supported, items: [{id, title, lastActivity, cwd,
    /// folderExists, openIn}], nextCursor}</c>, in the agent's order.
    /// </summary>
    private async Task HandleConversations(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'sessionId' parameter", ct);
            return;
        }
        if (await RefuseIfForeignAsync(client, request, sessionId, ct)) return;

        AcpConversationPage page;
        try
        {
            page = await _acp.ListConversationsAsync(sessionId, request.GetStringParam("query"), request.GetStringParam("cursor"), ct);
        }
        catch (KeyNotFoundException)
        {
            await client.ReplyErrorAsync(request, _journal.MissingCode(sessionId), _journal.DescribeMissing(sessionId), ct);
            return;
        }
        catch (AcpUserFacingException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, ex.Message, ct);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("acp.conversations", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, "The agent's conversations could not be read", ct);
            return;
        }

        var own = _journal.TryGet(sessionId, out var entry) ? entry.Cwd : null;
        var open = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chat in _journal.List())
            if (!chat.Exited && chat.AgentSessionId is { Length: > 0 } conversation) open[conversation] = chat.SessionId;
        var folders = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Exists(string folder)
            => folders.TryGetValue(folder, out var there) ? there : folders[folder] = Directory.Exists(folder);

        await client.ReplyAsync(request, new
        {
            sessionId,
            supported = page.Supported,
            items = page.Items.Select(c => new
            {
                id = c.Id,
                title = c.Title,
                lastActivity = c.LastActivity?.UtcDateTime,
                cwd = c.Cwd ?? own,
                folderExists = (c.Cwd ?? own) is { } folder && Exists(folder),
                openIn = open.GetValueOrDefault(c.Id),
            }).ToArray(),
            nextCursor = page.NextCursor,
        }, ct);
    }
}
