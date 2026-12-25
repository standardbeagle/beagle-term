using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Notifications;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Secrets;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Gives every host this window is connected to the public half of its signing key (<c>fleet.windowKey</c>), so that the host's tman can
/// tell the user's click from any other request. A host takes the first key it is offered and keeps it. When that is another
/// window's the user is told, once a host for as long as this window runs: nothing here or there changes it.
/// </summary>
internal sealed class WindowKeyHandOver(Func<string> publicKey, Action<string, object> notify)
{
    private readonly ConcurrentDictionary<string, bool> _told = new(StringComparer.Ordinal);

    /// <summary>Offers the key to a host the window has just subscribed to. Never throws: a host without the key asks for no grant.</summary>
    public async Task OfferAsync(string host, ISessionBridge bridge)
    {
        try
        {
            var key = await Task.Run(publicKey).ConfigureAwait(false);
            var r = await bridge.SendRequestAsync("fleet.windowKey", new { publicKey = key }).ConfigureAwait(false);
            if (r.IsError) { DiagnosticLog.Log($"[WindowKeyHandOver] {host} did not take this window's key: {r.Error?.Code}"); return; }
            var state = r.Result is { ValueKind: JsonValueKind.Object } o ? JsonPayload.String(o, "state") : null;
            if (state == "added") DiagnosticLog.Log($"[WindowKeyHandOver] {host} has this window's key now");
            if (Words(state, host) is { } words && _told.TryAdd(host, true)) Tell(host, words);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WindowKeyHandOver] no key for {host}: {ex.GetType().Name}");
        }
    }

    internal static string? Words(string? state, string host) => state switch
    {
        "other" => $"{host} trusts the key of another BeagleTerm window, so it can refuse to start a run early when you ask from this one. "
            + "Nothing was changed. If this is the window you use, remove ~/.tman/window-keys on that computer and connect again.",
        "not-private" => $"Other accounts on {host} can change ~/.tman/window-keys, so tman there does not use it. Run: chmod go-w ~/.tman/window-keys",
        _ => null,
    };

    private void Tell(string host, string words) => notify("notification:new", new Notification
    {
        Id = Guid.NewGuid().ToString("N"),
        SourceId = "window",
        Source = NotificationSource.PtySession,
        Severity = NotificationSeverity.Warning,
        Demand = NotificationDemand.Outcome,
        GroupKey = "window-key",
        DedupeKey = $"window-key:{host}",
        Title = "This window's key is not in use",
        Message = words,
    });
}
