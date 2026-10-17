using System.Collections.Concurrent;

namespace BeagleTerm.App;

/// <summary>
/// The frontend→GUI half of request cancellation: <c>rpc:cancel { correlationId }</c> cancels the
/// handler of the correlated request that is still running.
///
/// <para>
/// <c>lib/stores/rpc.ts</c> settles an aborted request locally at once, and used to leave the
/// backend to finish it unobserved. For most requests that is only wasted work; for a completion it
/// held the session's runspace and its dispatch chain, so the command the user typed next queued
/// behind an answer nobody would read. The dispatcher registers a token per correlated message;
/// a handler that can stop early reads <see cref="Token"/> (ambient, flowing through its awaits)
/// and passes it on — <c>SessionBridge</c> forwards a cancelled RPC to the daemon as
/// <c>$/cancelRequest</c>.
/// </para>
/// <para>
/// Ambient rather than a handler parameter because every handler is registered as
/// <c>Func&lt;JsonElement, Task&gt;</c>; a handler that ignores it is unchanged.
/// </para>
/// </summary>
internal sealed class GuiRequestCancellation
{
    /// <summary>The frontend's cancel message.</summary>
    public const string CancelType = "rpc:cancel";

    private static readonly AsyncLocal<CancellationToken> Current = new();

    /// <summary>
    /// The running request's cancellation, or <see cref="CancellationToken.None"/> outside a
    /// correlated request.
    /// </summary>
    public static CancellationToken Token => Current.Value;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a cancellable scope for <paramref name="correlationId"/> and makes its token
    /// ambient for the caller's async flow. Null for an uncorrelated message.
    /// </summary>
    public Scope? Begin(string? correlationId)
    {
        if (string.IsNullOrEmpty(correlationId)) return null;
        var cts = new CancellationTokenSource();
        _inFlight[correlationId] = cts;
        Current.Value = cts.Token;
        return new Scope(this, correlationId, cts);
    }

    /// <summary>Cancels the request <paramref name="correlationId"/> names, if it is still running.</summary>
    public bool Cancel(string? correlationId)
    {
        if (string.IsNullOrEmpty(correlationId) || !_inFlight.TryGetValue(correlationId, out var cts))
            return false;
        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Number of correlated requests in flight. Test seam.</summary>
    internal int Count => _inFlight.Count;

    internal sealed class Scope(GuiRequestCancellation owner, string correlationId, CancellationTokenSource cts) : IDisposable
    {
        public CancellationToken Token => cts.Token;

        // Unregistered, NOT disposed: work the handler started and did not await may still hold
        // the token, and registering on a disposed source's token throws. It owns no timer, so
        // dropping it is free.
        public void Dispose()
            => owner._inFlight.TryRemove(new KeyValuePair<string, CancellationTokenSource>(correlationId, cts));
    }
}
