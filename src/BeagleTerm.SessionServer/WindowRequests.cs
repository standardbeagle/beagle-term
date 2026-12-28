using System.Collections.Concurrent;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The one mechanism for a request only a BeagleTerm window can perform and answer: hand it to ONE
/// window as a notification carrying a fresh id, wait (bounded) for that window's answer, and settle
/// it exactly once. <c>desktop.forward</c> (<see cref="DesktopForwarding"/>) and <c>window.call</c>
/// (<see cref="WindowCallRpcHandler"/>) are two uses of it, each with its own pending set and cap.
///
/// <para>
/// What it guarantees, for every use: the number of requests waiting is bounded (<c>busy</c> past
/// it); only the window a request was handed to may settle it (another client's answer is refused);
/// a window that goes away fails what it was handed (<c>window-gone</c>) instead of leaving its
/// callers to the deadline; a deadline is <c>timeout</c>; and a request with no window to take it is
/// reported as such (null) so the caller can say "no window" in its own words.
/// </para>
///
/// <para>
/// The target window is chosen BEFORE the notification is written and recorded with the pending
/// entry, so a window fast enough to answer before the send returns still finds an entry naming it.
/// </para>
/// </summary>
internal sealed class WindowRequests(DesktopChangeFeed feed, int maxPending)
{
    /// <summary>
    /// What the window answered. <see cref="Reason"/> is a word from the use's own fixed set;
    /// <see cref="Owner"/> is desktop.forward's, <see cref="Detail"/> window.call's.
    /// </summary>
    internal sealed record Answer(bool Ok, JsonElement? Result, string? Reason, string? Owner = null, string? Detail = null)
    {
        /// <summary>The client id of the window the request was handed to (null when none took it).</summary>
        public string? Window { get; init; }
    }

    private sealed record Pending(string Window, TaskCompletionSource<Answer> Done);

    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    /// <summary>Requests waiting on a window (tests and diagnostics).</summary>
    public int PendingCount => _pending.Count;

    /// <summary>
    /// Hands <paramref name="method"/> to one window — <paramref name="preferWindow"/> when it is a
    /// window that takes it, else the newest — and waits for its answer. Null when no window took it.
    /// </summary>
    /// <param name="payloadFor">The notification's params for the request id it is given.</param>
    /// <param name="onlyWindow">The one window that may take it, when any other would not do.</param>
    public async Task<Answer?> SendAsync(string method, Func<string, object> payloadFor, TimeSpan timeout,
        string? preferWindow, CancellationToken ct, string? onlyWindow = null)
    {
        if (_pending.Count >= maxPending) return new Answer(false, null, "busy");
        var id = Guid.NewGuid().ToString("N");
        var done = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var payload = payloadFor(id);
        try
        {
            string? window = null;
            foreach (var candidate in onlyWindow is null ? feed.WindowsByPreference(preferWindow) : [onlyWindow])
            {
                // Recorded before it is sent: a fast window must find its entry, naming it.
                _pending[id] = new Pending(candidate, done);
                if (feed.NotifyWindow(candidate, method, payload)) { window = candidate; break; }
            }
            if (window is null) return null;
            try
            {
                return (await done.Task.WaitAsync(timeout, ct).ConfigureAwait(false)) with { Window = window };
            }
            // An answer that came in the same moment was told it settled this, so it does.
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !done.TrySetCanceled(CancellationToken.None))
            {
                return (await done.Task.ConfigureAwait(false)) with { Window = window };
            }
            catch (TimeoutException)
            {
                return new Answer(false, null, "timeout") { Window = window };
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Settles a request. Only the window it was handed to may answer it.</summary>
    public bool Complete(string windowClientId, string id, Answer answer) =>
        _pending.TryGetValue(id, out var p) && p.Window == windowClientId && p.Done.TrySetResult(answer);

    /// <summary>A window that goes away answers everything it was handed: it never will.</summary>
    public void ForgetWindow(string clientId)
    {
        foreach (var (_, p) in _pending)
            if (p.Window == clientId) p.Done.TrySetResult(new Answer(false, null, "window-gone"));
    }
}
