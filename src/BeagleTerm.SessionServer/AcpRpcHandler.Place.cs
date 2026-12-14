using System.Runtime.CompilerServices;
using BeagleTerm.Acp;
using BeagleTerm.Agents;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// An ACP chat's place (docs/design/agent-chat-improvements.md §6.3): the cwd the daemon started the agent in —
/// the journaled one, which <c>session/new</c> and <c>session/load</c> were given — and its git state.
///
/// <para>
/// Delivered three ways. <c>acp.created</c> and <c>acp.attached</c> carry it as it stands (<see cref="ChatPlaces.Peek"/>:
/// no git process on the reply's path), and each is followed by a background read; a turn's end
/// (<see cref="AcpService.SessionIdle"/>) reads again too. A read that differs from what this session was last told is
/// pushed as <c>acp.placeChanged</c>. <c>acp.place {sessionId}</c> reads now and answers it.
/// </para>
/// <para>
/// The push goes through the session's ordered, created-gated chain like every other notification, so it is journaled:
/// a replay may carry an older place, but <c>acp.attached</c> — after the replay — states the current one, and the
/// client keeps the last it heard. Reads happen only for a session somebody holds (the roots a window can see).
/// </para>
/// </summary>
internal sealed partial class AcpRpcHandler
{
    /// <summary>The daemon's place reader; null (a test handler) answers no place.</summary>
    internal ChatPlaces? Places { get; set; }

    /// <summary>What each live session was last told, so a read that changed nothing pushes nothing.</summary>
    private readonly ConditionalWeakTable<AgentSessionEntry, ChatPlace> _placeSent = new();

    private void RegisterPlace()
    {
        Action<string, AgentTurnSnapshot> onIdle = (sid, _) => RefreshPlaceInBackground(sid);
        _tracker.Track(() => _acp.SessionIdle += onIdle, () => _acp.SessionIdle -= onIdle);
        Register("acp.place", RpcWork.Plumbing, HandlePlace);
    }

    /// <summary>The session's place as it stands, recorded as told; null when there is none to give.</summary>
    private object? PlaceNow(string sessionId)
    {
        if (Places is not { } places || !_journal.TryGet(sessionId, out var entry)) return null;
        try
        {
            if (places.Peek(entry.Cwd) is not { } place) return null;
            _placeSent.AddOrUpdate(entry, place);
            return place.Wire();
        }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("acp place", ex);
            return null;
        }
    }

    /// <summary>Reads the place again off the caller's thread and pushes it when it changed and someone holds the chat.</summary>
    private void RefreshPlaceInBackground(string sessionId)
    {
        if (Places is not { } places || !_journal.TryGet(sessionId, out var entry) || _journal.OwnerOf(sessionId) is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await places.RefreshAsync(entry.Cwd).ConfigureAwait(false) is not { } place) return;
                if (_placeSent.TryGetValue(entry, out var told) && told == place) return;
                _placeSent.AddOrUpdate(entry, place);
                _surface.SendGated(sessionId, "acp.placeChanged", new { sessionId, place = place.Wire() });
            }
            catch (Exception ex)
            {
                RpcErrorScrub.LogFault("acp place refresh", ex);
            }
        });
    }

    /// <summary><c>acp.place {sessionId}</c> → <c>{sessionId, place}</c>: the place read now (git included).</summary>
    private async Task HandlePlace(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'sessionId' parameter", ct);
            return;
        }
        if (!_journal.TryGet(sessionId, out var entry))
        {
            await client.ReplyErrorAsync(request, _journal.MissingCode(sessionId), _journal.DescribeMissing(sessionId), ct);
            return;
        }

        ChatPlace? place = null;
        if (Places is { } places)
        {
            try { place = await places.RefreshAsync(entry.Cwd, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { RpcErrorScrub.LogFault("acp.place", ex); }
        }
        if (place is not null) _placeSent.AddOrUpdate(entry, place);
        await client.ReplyAsync(request, new { sessionId, place = place?.Wire() }, ct);
    }
}
