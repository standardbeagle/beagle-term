using System.Runtime.ExceptionServices;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Stops recorded work through its owning host, without needing a mounted desktop.
/// Bridge acquisition keeps the transport's daemon bootstrap policy; shutdown never calls
/// sm.connect to create a new session.
/// </summary>
internal sealed class DesktopShutdown(
    ISessionBridgeManager localBridgeManager,
    ITransportResolver transportResolver,
    SessionTransportRegistry? registry = null,
    Func<string, Task<bool>>? stopRawPty = null)
{
    /// <summary>
    /// The most one shutdown may take, across every bridge acquisition and stop RPC. The daemon
    /// heartbeats each request, so a stop it never finishes trips no silence deadline anywhere:
    /// without this the shutdown waited forever, the frontend's request with it, and the desktop's
    /// in-flight guard refused every retry. Generous on purpose — it must cover a cold connect
    /// (120-180s) plus the stops; past it the desktop is kept and the user can retry or force.
    /// </summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromMinutes(5);

    public async Task StopAsync(DesktopSnapshot desktop, IReadOnlyList<DesktopProcessBinding>? bindings = null)
    {
        bindings ??= [];
        using var budget = new CancellationTokenSource(Budget);
        var ct = budget.Token;
        var bridges = new Dictionary<string, ISessionBridge>();
        // Acquiring a bridge is where the connect deadline lives (120-180s for an unreachable
        // host). A failure is remembered for the rest of this shutdown, keyed like a success, so
        // the second row on a host that could not be reached does not pay that deadline again.
        var unreachable = new Dictionary<string, Exception>();
        var routes = new SessionManagerBridgeResolver(
            localBridgeManager, transportResolver, registry ?? new SessionTransportRegistry());

        // A RECORDED host (a persisted kind + uri) becomes a config; from there it is the same
        // config → manager → bridge path a live one takes.
        Task<ISessionBridge> Bridge(string? kind, string? uri)
        {
            if ((kind is null or "local") && string.IsNullOrEmpty(uri))
                return BridgeFor(new LocalTransportConfig());
            if (string.IsNullOrEmpty(uri) || !transportResolver.TryParse(uri, out var parsed) || parsed is null)
                throw new InvalidOperationException("Cannot resolve the recorded host");
            return BridgeFor(parsed);
        }

        async Task<ISessionBridge> BridgeFor(TransportConfig config)
        {
            var key = config.Uri ?? config.Kind;
            if (bridges.TryGetValue(key, out var existing)) return existing;
            if (unreachable.TryGetValue(key, out var failure))
                ExceptionDispatchInfo.Capture(failure).Throw();
            var manager = routes.ManagerFor(config)
                ?? throw new InvalidOperationException("No session bridge for the recorded host");
            try
            {
                return bridges[key] = await manager.GetOrCreateBridgeAsync(config, ct);
            }
            catch (Exception ex)
            {
                unreachable[key] = ex;
                throw;
            }
        }

        async Task<ISessionBridge> ProcessBridge(ProcessSnapshot process)
        {
            if (process.Type == "powershell" && (process.SourceKind is not null || process.SourceUri is not null))
                return await Bridge(process.SourceKind, process.SourceUri);
            var live = bindings.FirstOrDefault(b => b.Id == process.Id);
            if (live?.SessionManagerId is { } smId)
            {
                if (registry is null || !registry.TryGet(smId, out var config))
                    throw new InvalidOperationException("Cannot resolve the live session host");
                return await BridgeFor(config);
            }
            return await Bridge(process.SourceKind, process.SourceUri);
        }

        // A row that cannot be verified must not abort the whole desktop. Stop everything that
        // can be reached first, then report; the layout is retained so the user can retry or
        // force-forget, but the reachable sessions are already down and a later forget cannot
        // orphan them.
        var failures = new List<Exception>();

        async Task StopAttachmentAsync(AttachmentSnapshot attachment)
        {
            var owner = desktop.Processes.FirstOrDefault(p => p.Id == attachment.OwnerProcessId);
            ISessionBridge bridge;
            if (attachment.SourceKind is not null || attachment.SourceUri is not null)
                bridge = await Bridge(attachment.SourceKind, attachment.SourceUri);
            else if (owner is not null)
                bridge = await ProcessBridge(owner);
            else
            {
                // Shipped chat records omitted owner/source but DID record the daemon id.
                // Match that identity against the desktop's hosts; foreground is not evidence.
                if (string.IsNullOrEmpty(attachment.DaemonInstanceId))
                    throw new InvalidOperationException("Cannot verify the recorded agent host");
                var candidates = new HashSet<ISessionBridge>();
                foreach (var process in desktop.Processes.Where(p => p.Type == "powershell"
                    || bindings.Any(b => b.Id == p.Id && b.SessionManagerId is not null)))
                    candidates.Add(await ProcessBridge(process));
                var matches = new List<ISessionBridge>();
                foreach (var candidate in candidates)
                {
                    var health = await Call(ct, candidate, "health", new { });
                    if (health.GetProperty("instanceId").GetString() == attachment.DaemonInstanceId)
                        matches.Add(candidate);
                }
                if (matches.Count == 1)
                {
                    bridge = matches[0];
                }
                else if (attachment.Kind is "acp" or "copilot")
                {
                    // No exact instance match: the daemon that stamped the record has restarted,
                    // which is not evidence the chat is still there. Ask the reachable hosts
                    // whether they hold the session. Present on none is the daemon proving the
                    // record's work is gone — not a failure to verify — so skip it and let the
                    // rest of the desktop stop normally. This used to demand an exact instance
                    // match and retained the desktop forever.
                    // No candidate host means nothing was asked; that is not proof of absence.
                    if (candidates.Count == 0)
                        throw new InvalidOperationException("Cannot verify the recorded agent host");
                    var holders = new List<ISessionBridge>();
                    foreach (var candidate in candidates)
                    {
                        var listed = await Call(ct, candidate, attachment.Kind + ".list", new { });
                        if (listed.GetProperty("sessions").EnumerateArray().Any(s =>
                            s.GetProperty("sessionId").GetString() == attachment.Id))
                            holders.Add(candidate);
                    }
                    if (holders.Count == 0) return;
                    if (holders.Count > 1) throw new InvalidOperationException("Cannot verify the recorded agent host");
                    bridge = holders[0];
                    // The list query above already proved presence, so close directly rather than
                    // re-listing on the bridge below.
                    var closedDirect = await Call(ct, bridge,
                        attachment.Kind == "acp" ? "acp.close" : "copilot.kill", new { sessionId = attachment.Id });
                    if (!closedDirect.GetProperty(attachment.Kind == "acp" ? "closed" : "ok").GetBoolean())
                        throw new InvalidOperationException("Agent did not confirm shutdown");
                    return;
                }
                else
                {
                    throw new InvalidOperationException("Cannot verify the recorded agent host");
                }
            }
            if (attachment.Kind is "pty" or "claude")
            {
                await Stop(ct, bridge, new { processId = attachment.Id });
                return;
            }
            var method = attachment.Kind switch
            {
                "acp" => "acp.close",
                "copilot" => "copilot.kill",
                _ => throw new InvalidOperationException("Unknown session attachment kind")
            };
            // A journal list also covers exited/recovered chats. Missing means already closed,
            // not an error to suppress by interpreting an RPC error message.
            var list = await Call(ct, bridge, attachment.Kind + ".list", new { });
            if (!list.GetProperty("sessions").EnumerateArray().Any(s =>
                s.GetProperty("sessionId").GetString() == attachment.Id)) return;
            var closed = await Call(ct, bridge, method, new { sessionId = attachment.Id });
            if (!closed.GetProperty(attachment.Kind == "acp" ? "closed" : "ok").GetBoolean())
                throw new InvalidOperationException("Agent did not confirm shutdown");
        }

        foreach (var attachment in desktop.Attachments ?? [])
        {
            if (attachment.Kind is "widget" or "editor" or "viewer") continue;
            try { await StopAttachmentAsync(attachment); }
            catch (Exception ex) { failures.Add(ex); }
        }

        // What this desktop shows — facts, never a verdict. A session manager can hold terminals
        // other desktops and windows show (a tmux pane lives in its leader's session, a docked or
        // moved terminal keeps the one it was born in), so a manager stop NAMES what it ends and
        // the daemon keeps the rest (SessionManagerStopRule — the one owner of that decision).
        // Named: the daemon processes shown here, and the shells this desktop owns, by the key the
        // daemon knows them under — a PowerShell tab is the view of the shell it connected under
        // (its persisted key), and a PTY tile owns the session keyed on its own id. A pane riding
        // another tile's session names only its process, so the leader's shell (and whatever else
        // it runs) is kept. The same rule as the frontend's `namedForEnd`.
        static bool OwnsItsShell(ProcessSnapshot p)
            => p.Type == "powershell" || (p.Type == "pty" && (p.SessionKey ?? p.Id) == p.Id);
        var shown = desktop.Processes.Select(p => p.DaemonProcessId)
            .Concat((desktop.Attachments ?? []).Where(a => a.Kind is "pty" or "claude").Select(a => a.Id))
            .Concat(desktop.Processes.Where(OwnsItsShell).Select(p => p.SessionKey ?? p.Id))
            .OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

        Dictionary<string, object?> ManagerSelector(string field, string value, ProcessSnapshot process,
            bool legacyOnly = false)
        {
            // A live binding's manager id names the shell too when the tile owns it (the legacy
            // URI-keyed fallback has no session key the daemon could match).
            string[] named = field == "sessionManagerId" && OwnsItsShell(process) ? [.. shown, value] : shown;
            var selector = new Dictionary<string, object?> { [field] = value, ["processIds"] = named };
            if (legacyOnly) selector["legacyOnly"] = true;
            return selector;
        }

        async Task StopProcessAsync(ProcessSnapshot process)
        {
            var live = bindings.FirstOrDefault(b => b.Id == process.Id);
            if (process.Type == "pty" && live?.SessionId is { } rawId
                && stopRawPty is not null && await stopRawPty(rawId))
                return;
            if (process.Type is not ("powershell" or "pty"))
            {
                if (process.State == "exited") return;
                throw new InvalidOperationException("Unknown desktop process kind");
            }
            var bridge = await ProcessBridge(process);
            // A desktop-level PTY tile names the exact daemon process it runs (restore verifies
            // it by the same id), so that process is stopped first, by id: the tile's work is
            // that process, and ending it must not depend on which manager the key resolves to
            // today. Its manager is then asked to stop below, naming what this desktop shows; the
            // manager may be shared (a tmux pane's is its leader's), and the daemon keeps whatever
            // else runs in it. The id is daemon-minted and unique, so a stale one (a daemon restart
            // since it was recorded) answers found:false — gone, not a failure to verify; an
            // unreachable daemon or an RPC error throws and retains the desktop, as for every
            // other stop here.
            if (process.Type == "pty" && !string.IsNullOrEmpty(process.DaemonProcessId))
                await Stop(ct, bridge, new { processId = process.DaemonProcessId });
            // A PTY tile's session is keyed on what it was spawned under (its own id unless
            // recorded otherwise), the same key restore reconnects it with.
            var stopped = await Stop(ct, bridge, ManagerSelector("sessionKey", process.SessionKey ?? process.Id, process));
            if (!stopped.GetProperty("found").GetBoolean() && live?.SessionManagerId is { } sessionManagerId
                && (process.Type == "pty" || stopped.TryGetProperty("keylessSessionsPresent", out var legacy) && legacy.GetBoolean()))
            {
                stopped = await Stop(ct, bridge, ManagerSelector("sessionManagerId", sessionManagerId, process,
                    legacyOnly: process.Type == "powershell"));
                if (!stopped.GetProperty("found").GetBoolean())
                    throw new InvalidOperationException("The live session binding is stale; shutdown was not verified");
            }
            // The daemon kept the manager for terminals this desktop does not show. That is the
            // rule working — unless this tile's own work is among them: a PTY tile with no recorded
            // daemon process could not be named, so a kept process may be its own, still running.
            if (stopped.TryGetProperty("retained", out var retained) && retained.GetBoolean()
                && process.Type == "pty" && string.IsNullOrEmpty(process.DaemonProcessId)
                && stopped.TryGetProperty("keptProcessIds", out var keptIds)
                && keptIds.ValueKind == JsonValueKind.Array && keptIds.GetArrayLength() > 0)
                throw new InvalidOperationException("The tile's session holds other terminals; its own process could not be identified");
            if (stopped.TryGetProperty("keylessSessionsPresent", out var keyless) && keyless.GetBoolean())
                throw new InvalidOperationException("Cannot attribute a legacy URI-keyed session to this desktop");
            // A cold raw-PTY row (no live binding — e.g. after a GUI restart) may name a
            // GUI-owned transport that sm.stop's keyed managers do not cover, so a bare
            // found:false here used to be treated as "cannot prove it stopped" and retained the
            // desktop forever with no way to clear it. But reaching this line already means the
            // daemon answered sm.stop successfully (Stop()/Call() throw before here on an
            // unreachable daemon or an RPC error) — found:false from a daemon that DID answer is
            // the daemon proving the PTY is not there, not a failure to verify. Only an
            // unreachable daemon or a genuine RPC error must retain; both already throw earlier
            // in this method, so there is nothing left to guard here.
        }

        foreach (var process in desktop.Processes)
        {
            try { await StopProcessAsync(process); }
            catch (Exception ex) { failures.Add(ex); }
        }

        // Retire the live session-manager ids this desktop's processes were bound to, once the
        // daemon proves it no longer holds them. sm.stop does not say which manager it stopped,
        // and nothing else retires these: the frontend forgets the desktop, and the ids stayed in
        // the registry — with a BridgeSessionContext each — for the life of the window. A manager
        // another desktop still uses is still held, answers known:true, and is left alone. Only a
        // bridge this shutdown already holds is asked: retiring must never connect anywhere.
        if (registry is not null)
        {
            foreach (var smId in bindings.Select(b => b.SessionManagerId).OfType<string>().Distinct())
            {
                if (!registry.TryGet(smId, out var config)
                    || !bridges.TryGetValue(config.Uri ?? config.Kind, out var held)) continue;
                await SessionManagerRetirement.RetireIfGoneAsync(registry, held, smId, ct);
            }
        }

        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException("Could not stop all desktop work", failures);
    }

    internal static async Task<bool> StopRawPtyAsync(PtySessionManager manager, string id)
    {
        var session = manager.GetSession(id);
        if (session is null) return false;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscriptions = new EventSubscriptionTracker();
        EventHandler<PtyExitEventArgs> onExit = (_, _) => exited.TrySetResult();
        subscriptions.Track(() => session.Exited += onExit, () => session.Exited -= onExit);
        if (session.ExitCode is not null) exited.TrySetResult();
        session.Kill();
        // Disposal can mean detach on remote transports. Require an exit before removing the
        // binding, rather than treating CloseSession's removal from the GUI map as proof.
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        manager.CloseSession(id);
        return true;
    }

    private static async Task<JsonElement> Stop(CancellationToken ct, ISessionBridge bridge, object selector)
    {
        var result = await Call(ct, bridge, "sm.stop", selector);
        if (!result.GetProperty("stopped").GetBoolean())
            throw new InvalidOperationException("Session did not confirm shutdown");
        return result;
    }

    private static async Task<JsonElement> Call(CancellationToken ct, ISessionBridge bridge, string method, object payload)
    {
        var response = await bridge.SendRequestAsync(method, payload, ct);
        if (response.IsError || response.Result is not { ValueKind: JsonValueKind.Object } result)
            throw new InvalidOperationException($"Desktop shutdown RPC failed: {method}");
        return result;
    }
}

internal sealed record DesktopProcessBinding(string Id, string? SessionId, string? SessionManagerId);
