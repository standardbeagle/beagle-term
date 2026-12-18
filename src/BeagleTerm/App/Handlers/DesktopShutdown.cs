using System.Runtime.ExceptionServices;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Stops the part of a desktop's recorded work that its owning daemon cannot reach, without needing
/// a mounted desktop. Bridge acquisition keeps the transport's daemon bootstrap policy; shutdown
/// never calls sm.connect to create a new session.
///
/// <para>
/// <b>The owner's daemon ends its own host's work</b> (<c>DesktopWorkStop</c>, behind
/// <c>desktop.shutdown</c>). This window ends only what that daemon cannot: records on OTHER hosts,
/// which only this window holds bridges to; a live binding that resolves a legacy URI-keyed manager
/// (an id only this window knows); and its own raw PTYs. A record on the owner's host is reported in
/// <see cref="DesktopStopOutcome.OnOwnerHost"/> instead — the routing fact the owner cannot work out
/// for itself (a remote daemon cannot tell its own URI from another host's) — and left to it. It used
/// to stop everything itself, then had the daemon repeat its own host's part.
/// </para>
/// <para>
/// With no <see cref="DesktopWorkOwner"/> (the GUI's own layout, where no daemon owns the desktop)
/// every record is this window's to end, as before.
/// </para>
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

    /// <param name="forget">
    /// Records the user confirmed abandoning (<c>desktop:shutdown { forget }</c>): not attempted, so a host
    /// that cannot be reached is not waited for again. They are the caller's to tell the owner about.
    /// </param>
    /// <exception cref="DesktopStopException">Something could not be stopped; names each record and why.</exception>
    public async Task<DesktopStopOutcome> StopAsync(DesktopSnapshot desktop,
        IReadOnlyList<DesktopProcessBinding>? bindings = null, DesktopWorkOwner? owner = null,
        IReadOnlySet<string>? forget = null)
    {
        bindings ??= [];
        forget ??= new HashSet<string>();
        var ended = new List<string>();
        var onOwnerHost = new List<string>();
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
        TransportConfig ConfigOf(string? kind, string? uri)
        {
            if ((kind is null or "local") && string.IsNullOrEmpty(uri))
                return new LocalTransportConfig();
            if (string.IsNullOrEmpty(uri) || !transportResolver.TryParse(uri, out var parsed) || parsed is null)
                throw new InvalidOperationException("Cannot resolve the recorded host");
            return parsed;
        }

        Task<ISessionBridge> Bridge(string? kind, string? uri) => BridgeFor(ConfigOf(kind, uri));

        async Task<ISessionBridge> BridgeFor(TransportConfig config)
        {
            var key = config.Uri ?? config.Kind;
            if (bridges.TryGetValue(key, out var existing)) return existing;
            if (unreachable.TryGetValue(key, out var failure))
                ExceptionDispatchInfo.Capture(failure).Throw();
            var manager = routes.ManagerFor(config)
                ?? throw new InvalidOperationException("No session bridge for the recorded host");
            // Out of time before this host was even tried: that says nothing about the host.
            ct.ThrowIfCancellationRequested();
            try
            {
                return bridges[key] = await manager.GetOrCreateBridgeAsync(config, ct);
            }
            catch (Exception ex)
            {
                throw unreachable[key] = new DesktopHostUnreachableException(config, ex);
            }
        }

        TransportConfig ProcessConfig(ProcessSnapshot process)
        {
            if (process.Type == "powershell" && (process.SourceKind is not null || process.SourceUri is not null))
                return ConfigOf(process.SourceKind, process.SourceUri);
            var live = bindings.FirstOrDefault(b => b.Id == process.Id);
            if (live?.SessionManagerId is { } smId)
            {
                if (registry is null || !registry.TryGet(smId, out var config))
                    throw new InvalidOperationException("Cannot resolve the live session host");
                return config;
            }
            return ConfigOf(process.SourceKind, process.SourceUri);
        }

        Task<ISessionBridge> ProcessBridge(ProcessSnapshot process) => BridgeFor(ProcessConfig(process));

        // Which host a record runs on, compared by the transport's own identity (kind + connection
        // key), never by URI spelling: the owner's host string and a record's source URI can name one
        // host differently. A record whose host cannot be resolved is not the owner's — this window
        // tries it and reports the failure, which keeps the desktop.
        var ownerKey = OwnerHostKey(owner);
        bool OnOwner(Func<TransportConfig> config)
        {
            if (ownerKey is null) return false;
            try { return HostKey(config()) == ownerKey; }
            catch (InvalidOperationException) { return false; }
        }
        bool AttachmentOnOwner(AttachmentSnapshot attachment)
        {
            if (attachment.SourceKind is not null || attachment.SourceUri is not null)
                return OnOwner(() => ConfigOf(attachment.SourceKind, attachment.SourceUri));
            // No source and no owner process: only the instance-id search below can place it.
            return desktop.Processes.FirstOrDefault(p => p.Id == attachment.OwnerProcessId) is { } holder
                && OnOwner(() => ProcessConfig(holder));
        }

        // A row that cannot be verified must not abort the whole desktop. Stop everything that
        // can be reached first, then report; the layout is retained so the user can retry or
        // force-forget, but the reachable sessions are already down and a later forget cannot
        // orphan them.
        var failures = new List<DesktopStopFault>();
        void Failed(string id, string kind, Exception ex)
        {
            // The user already agreed to leave this one.
            if (!forget.Contains(id)) failures.Add(new(id, kind, (ex as DesktopHostUnreachableException)?.Config, ex));
        }

        async Task StopAttachmentAsync(AttachmentSnapshot attachment)
        {
            var holder = desktop.Processes.FirstOrDefault(p => p.Id == attachment.OwnerProcessId);
            ISessionBridge bridge;
            if (attachment.SourceKind is not null || attachment.SourceUri is not null)
                bridge = await Bridge(attachment.SourceKind, attachment.SourceUri);
            else if (holder is not null)
                bridge = await ProcessBridge(holder);
            else
            {
                // Shipped chat records omitted owner/source but DID record the daemon id.
                // Match that identity against the desktop's hosts; foreground is not evidence.
                if (string.IsNullOrEmpty(attachment.DaemonInstanceId))
                    throw new DesktopRecordUnplacedException();
                var candidates = new HashSet<ISessionBridge>();
                var unasked = false;
                foreach (var process in desktop.Processes.Where(p => p.Type == "powershell"
                    || bindings.Any(b => b.Id == p.Id && b.SessionManagerId is not null)))
                {
                    if (forget.Contains(process.Id)) { unasked = true; continue; }
                    try { candidates.Add(await ProcessBridge(process)); }
                    // Only a search: with an owner to ask, a host that cannot be reached is not an answer.
                    catch (DesktopHostUnreachableException) when (ownerKey is not null) { unasked = true; }
                }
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
                else if (attachment.Kind is "acp")
                {
                    // No exact instance match: the daemon that stamped the record has restarted,
                    // which is not evidence the chat is still there. Ask the reachable hosts
                    // whether they hold the session. Present on none is the daemon proving the
                    // record's work is gone — not a failure to verify — so skip it and let the
                    // rest of the desktop stop normally. This used to demand an exact instance
                    // match and retained the desktop forever.
                    // No candidate host means nothing was asked; that is not proof of absence.
                    if (candidates.Count == 0)
                        throw new DesktopRecordUnplacedException();
                    var holders = new List<ISessionBridge>();
                    foreach (var candidate in candidates)
                    {
                        var listed = await Call(ct, candidate, attachment.Kind + ".list", new { });
                        if (listed.GetProperty("sessions").EnumerateArray().Any(s =>
                            s.GetProperty("sessionId").GetString() == attachment.Id))
                            holders.Add(candidate);
                    }
                    if (holders.Count == 0)
                    {
                        // A host that was not asked may be the one holding it.
                        if (unasked) throw new DesktopRecordUnplacedException();
                        return;
                    }
                    if (holders.Count > 1) throw new DesktopRecordUnplacedException();
                    bridge = holders[0];
                    // The list query above already proved presence, so close directly rather than
                    // re-listing on the bridge below.
                    var closedDirect = await Call(ct, bridge, "acp.close", new { sessionId = attachment.Id });
                    if (!closedDirect.GetProperty("closed").GetBoolean())
                        throw new InvalidOperationException("Agent did not confirm shutdown");
                    return;
                }
                else
                {
                    // The same for a terminal: its daemon is gone, so every host the desktop uses is told to
                    // stop it by its id, which is minted once and held by one daemon at most. Once all of them
                    // have answered it runs on none.
                    if (candidates.Count == 0 || unasked) throw new DesktopRecordUnplacedException();
                    foreach (var candidate in candidates)
                        await Stop(ct, candidate, new { processId = attachment.Id });
                    return;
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
                _ => throw new InvalidOperationException("Unknown session attachment kind")
            };
            // A journal list also covers exited/recovered chats. Missing means already closed,
            // not an error to suppress by interpreting an RPC error message.
            var list = await Call(ct, bridge, attachment.Kind + ".list", new { });
            if (!list.GetProperty("sessions").EnumerateArray().Any(s =>
                s.GetProperty("sessionId").GetString() == attachment.Id)) return;
            var closed = await Call(ct, bridge, method, new { sessionId = attachment.Id });
            if (!closed.GetProperty("closed").GetBoolean())
                throw new InvalidOperationException("Agent did not confirm shutdown");
        }

        foreach (var attachment in desktop.Attachments ?? [])
        {
            // A binding (a panel, an editor, the pane layout) runs nothing.
            if (!BeagleTerm.Store.DesktopAttachmentKinds.IsSession(attachment.Kind)) continue;
            // A Copilot SDK chat (legacy): the SDK is gone, so nothing runs for it anywhere. Ended by saying so;
            // its transcript stays on its host (core data).
            if (attachment.Kind == BeagleTerm.Store.DesktopAttachmentKinds.Copilot)
            {
                ended.Add(attachment.Id);
                continue;
            }
            if (AttachmentOnOwner(attachment))
            {
                onOwnerHost.Add(attachment.Id);
                continue;
            }
            if (forget.Contains(attachment.Id)) continue;
            try
            {
                await StopAttachmentAsync(attachment);
                ended.Add(attachment.Id);
            }
            // This window cannot tell which host it is on (its process left the desktop, and nothing recorded a
            // host). The owner's daemon can: it holds the work, or minted the recorded instance id. Reported
            // as neither stopped nor routed, so the daemon decides, and refuses if it cannot place it either.
            catch (DesktopRecordUnplacedException) when (ownerKey is not null) { }
            catch (Exception ex) { Failed(attachment.Id, attachment.Kind, ex); }
        }

        // What this desktop shows — facts, never a verdict — by the one naming rule the daemon's
        // own desktop.shutdown uses (DesktopStopNames): its daemon processes and the shells its own
        // tabs own. The daemon keeps whatever else runs in a shared manager (SessionManagerStopRule).
        static bool OwnsItsShell(ProcessSnapshot p) => DesktopStopNames.OwnsItsShell(p);
        var shown = DesktopStopNames.Named(desktop);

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

        // A live binding on the owner's host that resolves a legacy URI-keyed manager: the daemon
        // cannot attribute such a manager to the record's key, and only this window knows the id.
        // legacyOnly makes the daemon refuse (an error reply) unless the id IS a current legacy
        // session, so a normal manager is never stopped here — the daemon ends it by its key.
        async Task<bool> StopLegacyBindingAsync(ProcessSnapshot process, string sessionManagerId)
        {
            var bridge = await ProcessBridge(process);
            var response = await bridge.SendRequestAsync("sm.stop",
                ManagerSelector("sessionManagerId", sessionManagerId, process, legacyOnly: true), ct);
            if (response.IsError) return false;
            if (response.Result is not { ValueKind: JsonValueKind.Object } result
                || !result.TryGetProperty("stopped", out var ok) || !ok.GetBoolean())
                throw new InvalidOperationException("Session did not confirm shutdown");
            return result.TryGetProperty("found", out var found) && found.GetBoolean();
        }

        async Task StopProcessAsync(ProcessSnapshot process)
        {
            var live = bindings.FirstOrDefault(b => b.Id == process.Id);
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
            var stopped = await Stop(ct, bridge, ManagerSelector("sessionKey", DesktopStopNames.ShellKey(process), process));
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
            // A browser or viewer tile is a view in this window: nothing on any host to stop, or to route.
            if (DesktopStopNames.IsWindowView(process)) continue;
            try
            {
                var live = bindings.FirstOrDefault(b => b.Id == process.Id);
                // This window's own raw PTY: no daemon holds it, wherever the desktop lives.
                if (process.Type == "pty" && live?.SessionId is { } rawId
                    && stopRawPty is not null && await stopRawPty(rawId))
                {
                    ended.Add(process.Id);
                    continue;
                }
                if (OnOwner(() => ProcessConfig(process)))
                {
                    onOwnerHost.Add(process.Id);
                    if (process.Type is "powershell" or "pty" && live?.SessionManagerId is { } smId
                        && await StopLegacyBindingAsync(process, smId))
                        ended.Add(process.Id);
                    continue;
                }
                if (forget.Contains(process.Id)) continue;
                await StopProcessAsync(process);
                ended.Add(process.Id);
            }
            catch (Exception ex) { Failed(process.Id, process.Type, ex); }
        }

        if (failures.Count > 0) throw new DesktopStopException(failures);

        // Retire the live session-manager ids this desktop's processes were bound to, once the
        // daemon proves it no longer holds them — run by the caller AFTER the owner's daemon has
        // ended its host's part, since that is when the owner-host managers go. sm.stop does not say
        // which manager it stopped, and nothing else retires these: the frontend forgets the
        // desktop, and the ids stayed in the registry — with a BridgeSessionContext each — for the
        // life of the window. A manager another desktop still uses is still held, answers
        // known:true, and is left alone. Only a bridge this shutdown already holds, or the owner's
        // (which the shutdown request itself just used), is asked: retiring never connects anywhere new.
        async Task RetireAsync()
        {
            if (registry is null) return;
            using var retireBudget = new CancellationTokenSource(SessionManagerRetirement.ProbeBudget * 3);
            foreach (var smId in bindings.Select(b => b.SessionManagerId).OfType<string>().Distinct())
            {
                if (!registry.TryGet(smId, out var config)) continue;
                ISessionBridge? held = bridges.GetValueOrDefault(config.Uri ?? config.Kind);
                if (held is null && OnOwner(() => config) && routes.ManagerFor(config) is { } manager)
                {
                    // The shutdown's own budget is gone with it; the owner's bridge is already up.
                    try { held = await manager.GetOrCreateBridgeAsync(config, retireBudget.Token); }
                    catch (Exception) { continue; }
                }
                if (held is not null)
                    await SessionManagerRetirement.RetireIfGoneAsync(registry, held, smId, retireBudget.Token);
            }
        }

        return new DesktopStopOutcome(ended, onOwnerHost, RetireAsync);
    }

    /// <summary>A host's identity for "is this the owner's host": kind and connection key.</summary>
    private static string HostKey(TransportConfig config) =>
        $"{config.Kind}:{config.ConnectionKey ?? config.Uri ?? config.Kind}";

    private string? OwnerHostKey(DesktopWorkOwner? owner)
    {
        if (owner is null) return null;
        if (owner.Host is null) return HostKey(new LocalTransportConfig());
        // An owner this window cannot parse leaves nothing to the owner: every record is ended here.
        return transportResolver.TryParse(owner.Host, out var parsed) && parsed is not null ? HostKey(parsed) : null;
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

/// <summary>
/// One record a shutdown could not end: <see cref="Unreachable"/> names the host when the reason is that no
/// bridge to it could be had. <see cref="Cause"/> is for the log, never for the window.
/// </summary>
internal sealed record DesktopStopFault(string Id, string Kind, TransportConfig? Unreachable, Exception Cause);

/// <summary>A shutdown that ended what it could and kept the desktop for the rest.</summary>
internal sealed class DesktopStopException(IReadOnlyList<DesktopStopFault> faults)
    : Exception("Could not stop all desktop work", faults.Count == 1 ? faults[0].Cause : new AggregateException(faults.Select(f => f.Cause)))
{
    public IReadOnlyList<DesktopStopFault> Faults { get; } = faults;
}

/// <summary>No bridge to a record's host could be had.</summary>
internal sealed class DesktopHostUnreachableException(TransportConfig config, Exception inner)
    : Exception("The recorded host could not be reached", inner)
{
    public TransportConfig Config { get; } = config;
}

/// <summary>A record names no host this window can work out.</summary>
internal sealed class DesktopRecordUnplacedException() : InvalidOperationException("Cannot verify the recorded agent host");

internal sealed record DesktopProcessBinding(string Id, string? SessionId, string? SessionManagerId);

/// <summary>
/// The daemon that owns a desktop: <see cref="Host"/> null for this computer's, otherwise the host
/// string the desktop backend reaches it by. Its host's work is that daemon's to end.
/// </summary>
internal sealed record DesktopWorkOwner(string? Host);

/// <summary>
/// What a GUI-side shutdown did: <see cref="Stopped"/> — the records this window ended or proved gone
/// (the daemon's <c>stopped</c>); <see cref="OnOwnerHost"/> — the records it routed to the owner's own
/// host and left to it (the daemon's <c>onOwnerHost</c>); and <see cref="RetireAsync"/>, run after
/// the owner's daemon has ended its part, to retire the session-manager ids that went with it.
/// </summary>
internal sealed record DesktopStopOutcome(IReadOnlyList<string> Stopped, IReadOnlyList<string> OnOwnerHost,
    Func<Task> RetireAsync)
{
    public static readonly DesktopStopOutcome None = new([], [], () => Task.CompletedTask);
}
