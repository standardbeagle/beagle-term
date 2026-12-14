using System.Runtime.CompilerServices;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A <c>/claude</c> chat's place (docs/design/agent-chat-improvements.md §6.3) — a pipes process's own directory
/// (<see cref="CurrentCwdOf"/>: it follows Claude's own <c>/cd</c>) and its git state, read by <see cref="ChatPlaces"/>.
///
/// <para>
/// The <c>process.spawn</c> and <c>process.attach</c> replies of a pipes process carry it as it stands (no git process
/// on the reply's path) and a background read follows; a turn's end (<see cref="ManagedProcess.TurnEnded"/>) reads
/// again. A read that differs from what was last told is pushed to the process's holder as
/// <c>process.placeChanged {processId, place}</c>. <c>process.place {processId}</c> reads now and answers it. A PTY
/// carries none: its place is the activity push's (<c>process.activity</c>'s <c>place</c>), and git is not read for it.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>The daemon's place reader; null (a test handler) answers no place.</summary>
    internal ChatPlaces? ChatPlaces { get; set; }

    private readonly ConditionalWeakTable<ManagedProcess, ChatPlace> _chatPlaceSent = new();

    private void RegisterChatPlaceMethods() => Register("process.place", RpcWork.Plumbing, HandleProcessPlace);

    /// <summary>
    /// A pipes process's place as it stands, recorded as told, and its turn ends hooked; null for a PTY or when there
    /// is no place to give.
    /// </summary>
    private object? ChatPlaceNow(ManagedProcess managed)
    {
        if (managed.HasScreen || ChatPlaces is not { } places) return null;
        managed.TurnEnded ??= RefreshChatPlaceInBackground;
        try
        {
            if (places.Peek(CurrentCwdOf(managed)) is not { } place) return null;
            _chatPlaceSent.AddOrUpdate(managed, place);
            return place.Wire();
        }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("process place", ex);
            return null;
        }
    }

    /// <summary>Reads a pipes process's place again off the caller's thread; pushes it to the holder when it changed.</summary>
    private void RefreshChatPlaceInBackground(ManagedProcess managed)
    {
        if (managed.HasScreen || ChatPlaces is not { } places || !TryGetOwnerClient(managed.Id, out _)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await places.RefreshAsync(CurrentCwdOf(managed)).ConfigureAwait(false) is not { } place) return;
                if (_chatPlaceSent.TryGetValue(managed, out var told) && told == place) return;
                _chatPlaceSent.AddOrUpdate(managed, place);
                if (!TryGetOwnerClient(managed.Id, out var owner)) return;
                await owner.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.placeChanged",
                    new { processId = managed.Id, place = place.Wire() }), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RpcErrorScrub.LogFault("process place refresh", ex);
            }
        });
    }

    /// <summary><c>process.place {processId}</c> → <c>{processId, place}</c>: a pipes process's place read now (git included).</summary>
    private async Task HandleProcessPlace(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'processId' parameter", cancellationToken);
            return;
        }
        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found", ProcessNotFoundData(processId), cancellationToken);
            return;
        }

        ChatPlace? place = null;
        if (!managed.HasScreen && ChatPlaces is { } places)
        {
            managed.TurnEnded ??= RefreshChatPlaceInBackground;
            try { place = await places.RefreshAsync(CurrentCwdOf(managed), cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { RpcErrorScrub.LogFault("process.place", ex); }
            if (place is not null) _chatPlaceSent.AddOrUpdate(managed, place);
        }
        await client.WriteResponseAsync(request.Id, new { processId, place = place?.Wire() }, cancellationToken);
    }
}
