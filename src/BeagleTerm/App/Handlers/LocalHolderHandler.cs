using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's side of a local socket held by a daemon it will not use (<see cref="LocalDaemonHolder"/>): what the
/// banner shows, and its one button.
/// <list type="bullet">
/// <item><c>connection:getLocalHolder</c> → the current holder (<see cref="Payload"/>), for a page that loaded after
/// <c>connection:localHolder</c> was sent.</item>
/// <item><c>connection:stopLocalHolder {pid}</c> → "Stop it and start fresh": a graceful <c>server.shutdown</c> over the
/// socket, a kill if that fails and the process is ours to kill, then this window's own connect. The pid must be the
/// holder's (a stale banner stops nothing). Answers <c>{stopped, connected, message}</c>.</item>
/// <item><c>connection:getLocalServer</c> → whether this computer's server is being started and for how long, and whether it
/// answers (<see cref="ServerPayload"/>), for a page that loaded after <c>connection:localServer</c> was sent.</item>
/// <item><c>connection:restartLocalServer</c> → "Restart it", for one that does not get there or does not answer. Answers
/// <c>{restarted, message}</c>.</item>
/// </list>
/// </summary>
internal sealed class LocalHolderHandler(MessageSender sender, LocalSessionBridgeManager local) : IMessageHandler
{
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("connection:getLocalHolder", p =>
        {
            sender.Reply("connection:getLocalHolder", RequestIds.From(p), Payload(local.RefusedHolder));
            return Task.CompletedTask;
        });
        register("connection:stopLocalHolder", StopAsync);
        register("connection:getLocalServer", p =>
        {
            sender.Reply("connection:getLocalServer", RequestIds.From(p), ServerPayload(local));
            return Task.CompletedTask;
        });
        register("connection:restartLocalServer", RestartAsync);
    }

    private async Task RestartAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var (restarted, message) = local.ServerStart.Pending is not null
                ? local.RestartStarting() is { } why ? (false, why) : (true, (string?)null)
                : await local.RestartNotAnsweringAsync(CancellationToken.None).ConfigureAwait(false);
            // Composed by the manager for the user: fixed sentences.
            sender.Reply("connection:restartLocalServer", ids, new Dictionary<string, object?> { ["restarted"] = restarted, ["message"] = message });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalHolderHandler] restart failed: {ex}");
            sender.ReplyError("connection:restartLocalServer", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// The wire shape of this computer's server: <c>startingMs</c> so far, null when none is being started;
    /// <c>notAnswering</c>, for one that is there and silent. <c>keepsTerminals</c>: its terminals run in a process of their
    /// own (Windows), so ending it leaves them running. <c>problem</c>: what stops it, a sentence for the user; it goes on by
    /// itself once that is cleared, as long as <c>startingMs</c> says it is there.
    /// </summary>
    internal static Dictionary<string, object?> ServerPayload(LocalSessionBridgeManager local) => new()
    {
        ["startingMs"] = local.ServerStart.Pending is { } starting ? (long)starting.For.TotalMilliseconds : null,
        ["notAnswering"] = local.NotAnswering is not null,
        ["problem"] = local.ServerStart.Problem,
        ["keepsTerminals"] = OperatingSystem.IsWindows(),
    };

    /// <summary>The wire shape of a holder; <c>held: false</c> when there is none.</summary>
    internal static Dictionary<string, object?> Payload(LocalDaemonHolder? holder)
    {
        if (holder is null) return new() { ["held"] = false };
        var self = LocalProcessIdentity.Current();
        return new()
        {
            ["held"] = true,
            ["pid"] = holder.Pid,
            ["sessionId"] = holder.SessionId,
            // "yes" / "no" / "unknown": unknown is a token this window may not read (elevated, or another user).
            ["elevated"] = holder.Elevated switch { true => "yes", false => "no", null => "unknown" },
            ["ownSessionId"] = self.SessionId,
            ["ownElevated"] = self.Elevated,
        };
    }

    private async Task StopAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        int? pid = payload.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : null;
        try
        {
            var outcome = await local.StopRefusedHolderAndStartFreshAsync(pid, CancellationToken.None).ConfigureAwait(false);
            sender.Reply("connection:stopLocalHolder", ids, new Dictionary<string, object?>
            {
                ["stopped"] = outcome.Stopped,
                ["connected"] = outcome.Connected,
                // Composed by the manager for the user: fixed sentences, no paths.
                ["message"] = outcome.Message,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalHolderHandler] stop failed: {ex}");
            sender.ReplyError("connection:stopLocalHolder", ids, ErrorSanitizer.ForClient(ex));
        }
    }
}
