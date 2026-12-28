using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>sm:reconnect</c> and <c>sm:cancel-reconnect</c>: the user's controls over a session
/// manager's connection. Split out of <see cref="SmHandler"/>; these two own the per-manager
/// reconnect attempts and nothing else.
/// </summary>
internal sealed class SmReconnectHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly ITransportResolver _transportResolver;
    private readonly SessionTransportRegistry _registry;
    private readonly Action<ISessionBridge, string?> _wire;
    private readonly BridgeRequestPipeline _pipeline;

    /// <summary>
    /// Guards against duplicate in-flight reconnects for the same session manager ID.
    /// Each entry is cancelled and replaced when a new sm:reconnect arrives for the same ID.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

    public SmReconnectHandler(MessageSender sender, ITransportResolver transportResolver,
        SessionTransportRegistry registry, Action<ISessionBridge, string?> wire, BridgeRequestPipeline pipeline)
    {
        _sender = sender;
        _transportResolver = transportResolver;
        _registry = registry;
        _wire = wire;
        _pipeline = pipeline;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("sm:reconnect", HandleSmReconnectAsync);
        register("sm:cancel-reconnect", HandleSmCancelReconnectAsync);
    }

    /// <summary>
    /// Test seam: the CTS currently tracked for a session manager, or null. Exposed because the
    /// defect it guards — a superseded attempt evicting its successor's entry — is invisible from
    /// outside until a later <c>sm:cancel-reconnect</c> silently does nothing.
    /// </summary>
    internal CancellationTokenSource? TrackedReconnect(string sessionManagerId)
        => _reconnectCts.TryGetValue(sessionManagerId, out var cts) ? cts : null;

    private Task HandleSmReconnectAsync(JsonElement payload)
    {
        const string method = "sm:reconnect";
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, method, ids);
        var sessionManagerId = ids.SessionManagerId;

        // Every refusal is answered (it used to be a silent no-op): a caller that asked for a
        // reconnect must be able to tell "nothing to reconnect" from a lost request.
        if (sessionManagerId is null || !_registry.TryGet(sessionManagerId, out var config))
        {
            scope.Error("Unknown session manager; nothing to reconnect");
            return Task.CompletedTask;
        }

        // The registry gives a local session no key (it is on no remote host); the local server is a manager like any
        // other here, and a user whose local server could not be brought back pressed Reconnect and was refused.
        var connectionKey = config is LocalTransportConfig
            ? TransportConfig.LocalConnectionKey
            : SessionTransportRegistry.GetConnectionKey(config);
        if (connectionKey is null)
        {
            scope.Error("This session does not reconnect");
            return Task.CompletedTask;
        }

        // The local daemon holds this session's link to its host: it tries, and reports the states itself.
        if (config is { ServedByLocalDaemon: true } and not LocalTransportConfig)
            return RelayAsync("sm.reconnect", sessionManagerId, scope);

        // Cancel any existing in-flight reconnect for this session manager.
        // The superseded attempt may already be in its finally, disposing this very CTS.
        if (_reconnectCts.TryRemove(sessionManagerId, out var existing))
            CancelQuietly(existing);

        var cts = new CancellationTokenSource();
        _reconnectCts[sessionManagerId] = cts;

        // Emit immediate reconnecting state so the frontend updates without waiting
        // for the connection manager to fire its first state transition.
        _sender.Send("sm:state-changed", new
        {
            sessionManagerId,
            state = "reconnecting",
            failureReason = (string?)null
        });
        // The request is answered once the attempt is started; its outcome arrives as state.
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["state"] = "reconnecting",
        });

        // Fire-and-forget: reconnect runs asynchronously; connection state events
        // emitted by EventBridge will keep the frontend updated thereafter.
        //
        // NOT Task.Run(..., cts.Token): a token cancelled before the delegate is scheduled (a
        // second sm:reconnect or sm:cancel-reconnect arriving at once) makes Task.Run skip the
        // delegate entirely — and with it the finally below, leaking the registry entry and the
        // CTS. The delegate observes the token itself.
        _ = Task.Run(async () =>
        {
            try
            {
                cts.Token.ThrowIfCancellationRequested();

                if (_transportResolver.TriggerReconnect(connectionKey))
                    return;

                // TriggerReconnect returned false (e.g., WSL — no config cached).
                // Fall back to GetOrCreateBridgeAsync so the manager bootstraps fresh.
                var manager = _transportResolver.GetBridgeManager(config);
                if (manager is not null)
                {
                    var reconnectProgress = new SyncProgress<ConnectionProgress>(p =>
                        _sender.Send("sm:connecting", new { sessionManagerId, stage = p.Stage, message = p.Message }));
                    var bridge = await manager.GetOrCreateBridgeAsync(config, cts.Token, reconnectProgress)
                        .ConfigureAwait(false);
                    _wire(bridge, sessionManagerId);
                    // Re-negotiate capabilities on reconnect (tmux detach/reattach).
                    await SmConnectHandler.NegotiateCapabilitiesAsync(_sender, bridge, sessionManagerId)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // sm:cancel-reconnect fired — no state update needed.
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[SmHandler] HandleSmReconnectAsync failed: {ex}");
                _sender.Send("sm:state-changed", new
                {
                    sessionManagerId,
                    state = "failed",
                    failureReason = ErrorSanitizer.ForClient(ex)
                });
            }
            finally
            {
                // Remove THIS entry only. A by-key removal evicts whatever is registered under the
                // id now — which, after a second sm:reconnect superseded this one, is the
                // SUCCESSOR's CTS: it then runs untracked, sm:cancel-reconnect finds nothing to
                // cancel, and a third reconnect races it. Same reasoning, same shape, as
                // RemoteConnectionManagerBase.StartReconnect.
                ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_reconnectCts)
                    .Remove(new KeyValuePair<string, CancellationTokenSource>(sessionManagerId, cts));
                cts.Dispose();
            }
        });

        return Task.CompletedTask;
    }

    private async Task RelayAsync(string method, string sessionManagerId, ReplyScope scope)
    {
        var reply = await _pipeline.SendAsync(sessionManagerId, method,
            new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId }, scope);
        if (reply.Answered) return;
        if (reply.TryGetResult(out var result)) scope.Result(MessageSenderReplyExtensions.Flatten(result));
        else scope.Error(reply.Refusal?.Message ?? BridgeRefusals.NoResult(method));
    }

    /// <summary>
    /// Cancels a reconnect's CTS that its own task may be disposing concurrently (the task's
    /// finally disposes it). A disposed CTS means that attempt has already ended — nothing to do.
    /// </summary>
    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* the attempt already finished */ }
    }

    /// <summary>
    /// Stops a reconnect or connect in flight for a session manager — the user's way out of a
    /// connect that will not finish. Answers <c>sm:cancel-reconnect:result { sessionManagerId,
    /// cancelled }</c> (whether anything was in flight to cancel) on every path but a missing id,
    /// which is <c>sm:cancel-reconnect:error</c>.
    /// </summary>
    private Task HandleSmCancelReconnectAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "sm:cancel-reconnect", ids);
        var sessionManagerId = ids.SessionManagerId;

        if (sessionManagerId is null)
        {
            scope.Error("sm:cancel-reconnect must name a session manager");
            return Task.CompletedTask;
        }

        // The local daemon tries this session's link: only it can stop, and it reports the state itself.
        if (_registry.TryGet(sessionManagerId, out var held) && held is { ServedByLocalDaemon: true } and not LocalTransportConfig)
            return RelayAsync("sm.cancelReconnect", sessionManagerId, scope);

        var cancelled = false;
        // Cancel any in-flight reconnect task tracked in this handler.
        if (_reconnectCts.TryRemove(sessionManagerId, out var cts))
        {
            CancelQuietly(cts);
            cancelled = true;
            // This handler announced that attempt as `reconnecting`, and the attempt's own catch
            // swallows the cancellation, so nothing else will ever say it ended: the banner sat on
            // "Reconnecting..." after Cancel until the frontend gave up on a confirmation. Say it
            // here, where a cancel is known to be the user's (a superseding sm:reconnect removes
            // the entry itself and never reaches this).
            _sender.Send("sm:state-changed", new
            {
                sessionManagerId,
                state = "disconnected",
                failureReason = "cancelled"
            });
        }

        // Also cancel the underlying manager's bootstrap AND its reconnect loop. CancelConnect
        // reaches an initial connect, never the manager's own reconnect loop, so the "Cancel
        // reconnection" button (StatusBar, OverlayStack) left a dropped host retrying for up to
        // 30 attempts (~13 minutes) with nothing the user could do to stop it.
        if (_registry.TryGet(sessionManagerId, out var config))
        {
            var connectionKey = SessionTransportRegistry.GetConnectionKey(config);
            if (connectionKey is not null)
            {
                if (_transportResolver.CancelConnect(connectionKey))
                    cancelled = true;
                // Reports nothing back: `cancelled` covers connects only, a stopped reconnect loop
                // is observed through the connection state it publishes.
                _transportResolver.CancelReconnect(connectionKey);
            }
        }

        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["cancelled"] = cancelled,
        });
        return Task.CompletedTask;
    }
}
