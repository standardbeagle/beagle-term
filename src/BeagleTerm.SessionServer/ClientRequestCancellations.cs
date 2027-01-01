using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One client's cancellable in-flight requests, and the <c>$/cancelRequest</c> notification that
/// cancels one of them.
///
/// <para>
/// A completion request is keystroke-rate and is superseded the moment the user types on: the
/// frontend aborts it locally. The daemon used to run it to the end anyway — <c>TabExpansion2</c>
/// on the session's one runspace, on the same ordering chain as <c>sm.exec</c> and
/// <c>ps.resolveCommand</c> — so a user who paused, then pressed Enter, queued the command behind
/// a completion nobody would read. The bridge now sends <c>$/cancelRequest {id}</c> when its
/// caller cancels, and this cancels the request's handler token: a request still queued on its
/// chain is skipped when it reaches the head (so the chain's order is untouched), and a running
/// completion stops its pipeline.
/// </para>
/// <para>
/// Only methods that are safe to abandon midway are cancellable
/// (<see cref="DispatchOrdering.IsCancellable"/>): reads with no side effect, and the few that leave
/// something whole wherever they are stopped. The handler token of
/// every other request remains the server lifetime, so a client can never cancel a mutation
/// halfway. Ids are the client's own and the map is per client, so one client cannot cancel
/// another's request.
/// </para>
/// </summary>
internal sealed class ClientRequestCancellations
{
    /// <summary>The notification that cancels a request: <c>{ "id": &lt;request id&gt; }</c>.</summary>
    public const string CancelMethod = "$/cancelRequest";

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);

    /// <summary>Number of cancellable requests in flight. Test seam.</summary>
    internal int Count => _inFlight.Count;

    /// <summary>
    /// A token source for <paramref name="request"/> linked to <paramref name="serverToken"/>, or
    /// null when the request is not cancellable. The caller hands its token to the handler and
    /// calls <see cref="End"/> when the request is done.
    /// </summary>
    public CancellationTokenSource? Begin(JsonRpcRequest request, CancellationToken serverToken)
    {
        if (request.IsNotification || !DispatchOrdering.IsCancellable(request.Method)) return null;
        if (KeyOf(request.Id) is not { } key) return null;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        // A reused id replaces the entry; the older request simply becomes uncancellable.
        _inFlight[key] = cts;
        return cts;
    }

    /// <summary>Forgets <paramref name="request"/>'s token source (only if it is still the one registered).</summary>
    public void End(JsonRpcRequest request, CancellationTokenSource? cts)
    {
        if (cts is null) return;
        if (KeyOf(request.Id) is { } key)
            _inFlight.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
        cts.Dispose();
    }

    /// <summary>
    /// Handles a <see cref="CancelMethod"/> notification. Returns true when it named a request
    /// still in flight (which is now cancelled); an unknown or finished id is ignored.
    /// </summary>
    public bool Cancel(JsonRpcRequest cancel)
    {
        if (cancel.GetParam("id") is not { } idEl) return false;
        object? id = idEl.ValueKind switch
        {
            JsonValueKind.Number when idEl.TryGetInt64(out var n) => n,
            JsonValueKind.String => idEl.GetString(),
            _ => null,
        };
        if (KeyOf(id) is not { } key || !_inFlight.TryGetValue(key, out var cts)) return false;
        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false; // finished between the lookup and the cancel
        }
    }

    // Numbers and strings are distinct id spaces in JSON-RPC; keep them distinct here.
    private static string? KeyOf(object? id) => id switch
    {
        long n => "n:" + n,
        string s => "s:" + s,
        _ => null,
    };
}
