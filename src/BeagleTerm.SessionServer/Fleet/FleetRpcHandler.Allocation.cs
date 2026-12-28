using System.Text.Json;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// <c>fleet.allocation</c>, <c>fleet.subscribe</c>, <c>fleet.reserve</c>, <c>fleet.unreserve</c>,
/// <c>fleet.cancel</c>, <c>fleet.retry</c>, <c>fleet.stats</c> (docs/features/fleet-allocation.md), with the identity rules of the lease
/// methods: a caller is the process its token proves (or a remote process a window speaks for); the
/// window acts as the user, and something that is not the caller's own is cancelled only by the
/// window with <c>force: "user"</c>, after the window's confirm.
/// <para>
/// Where a request is decided: a reservation on THIS daemon's own host (no <c>machine</c>, or its own
/// name) is taken here, on every daemon, so a subagent's slot is booked where it runs. The snapshot,
/// and reservations and cancels on other machines, belong to the aggregator (the window's local daemon,
/// <see cref="FleetAllocations.Aggregates"/>) — which is NOT the lease-table owner when the inventory names
/// a hub. Any other daemon hands those to a window, exactly as it does a lease, marked
/// <c>plane: "allocation"</c> (<see cref="PlaneOf"/>) so the window performs it on the aggregator.
/// </para>
/// </summary>
internal sealed partial class FleetRpcHandler
{
    private async Task RouteAllocation(ServerClient client, JsonRpcRequest request, string method, CancellationToken ct)
    {
        if (request.GetStringParam(ProcessTokens.Param) is null) client.TryDeclareWindow(request);
        var alloc = Allocations;
        if (alloc is null) { await FailAsync(client, request, "not-here", ct); return; }

        switch (method)
        {
            case "fleet.allocation":
                // {since, instanceId}: the revision a reader that takes steps already holds. {watching: false}: a window that only shows the fleet in passing.
                // {looking: false}: one nobody has touched for a while.
                if (alloc.Aggregates)
                {
                    long? since = request.GetParam("since") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var rev) ? rev : null;
                    await client.ReplyAsync(request, alloc.SnapshotSince(since, request.GetStringParam("instanceId"),
                        watching: request.GetParam("watching") is not { ValueKind: JsonValueKind.False },
                        looking: request.GetParam("looking") is not { ValueKind: JsonValueKind.False }), ct);
                }
                else await ForwardFromHereAsync(client, request, method, needsHolder: false, ct);
                return;

            case "fleet.subscribe":
            {
                if (!alloc.Aggregates) { await FailAsync(client, request, "not-here", ct); return; }
                if (!alloc.Subscribe(client.Id, line => client.WriteLineAsync(line, CancellationToken.None), request.GetParam("steps") is { ValueKind: JsonValueKind.True }))
                { await FailAsync(client, request, "busy", ct); return; }
                var snap = alloc.Snapshot();
                await client.ReplyAsync(request, new { rev = snap.Rev, snapshot = snap }, ct);
                return;
            }

            case "fleet.unsubscribe":
                alloc.Unsubscribe(client.Id);
                await client.ReplyAsync(request, new { unsubscribed = true }, ct);
                return;

            case "fleet.reserve":
            {
                var machine = request.GetStringParam("machine");
                var here = string.IsNullOrEmpty(machine) || string.Equals(machine, alloc.LocalMachine, StringComparison.OrdinalIgnoreCase);
                if (here || alloc.Aggregates) await ReserveAsync(client, request, here ? alloc.LocalMachine : machine!, ct);
                else await ForwardFromHereAsync(client, request, method, needsHolder: true, ct);
                return;
            }

            case "fleet.unreserve":
            {
                var id = request.GetStringParam("allocationId");
                var all = request.GetParam("all") is { ValueKind: JsonValueKind.True };
                if ((id is not null && alloc.Holds.Get(id) is not null) || alloc.Aggregates || all)
                    await UnreserveAsync(client, request, cancel: false, ct);
                else await ForwardFromHereAsync(client, request, method, needsHolder: false, ct);
                if (all && !alloc.Aggregates && _forwardedReserves.ContainsKey(CallerIdentity.Of(client, request).ProcessId ?? ""))
                    _ = ForwardFromHereSilentlyAsync(client, request);
                return;
            }

            case "fleet.cancel":
            {
                var id = request.GetStringParam("allocationId");
                if (id is not null && alloc.Holds.Get(id) is not null) await UnreserveAsync(client, request, cancel: true, ct);
                else if (alloc.Aggregates) await CancelAsync(client, request, ct);
                else await ForwardFromHereAsync(client, request, method, needsHolder: false, ct);
                return;
            }

            case "fleet.stats":
                // The run history lives with the aggregator (FleetRunCollector); another daemon asks through a window.
                if (alloc.Aggregates && alloc.Runs is { } runs)
                {
                    int? days = request.GetParam("days") is { ValueKind: JsonValueKind.Number } d && d.TryGetInt32(out var n) ? n : null;
                    await client.ReplyAsync(request, runs.Stats(FleetRunStats.ClampDays(days)), ct);
                }
                else await ForwardFromHereAsync(client, request, method, needsHolder: false, ct);
                return;

            case "fleet.overuseReply":
                // The incident lives with the aggregator's over-use check; another daemon's agent answers through a window.
                if (alloc.Aggregates) await OveruseReplyAsync(client, request, ct);
                else await ForwardFromHereAsync(client, request, method, needsHolder: false, ct);
                return;

            case "fleet.startNow":
            case "fleet.prio":
                // The queue controls act on tman runs the aggregator polls; another daemon's agent asks through a window.
                if (!alloc.Aggregates) await ForwardFromHereAsync(client, request, method, needsHolder: false, ct);
                else if (method == "fleet.startNow") await StartNowAsync(client, request, ct);
                else await PrioAsync(client, request, ct);
                return;

            case "fleet.retry":
                // A hold lives on the daemon that took it (the spawn gate's, on its terminal's host):
                // there is nowhere to forward a retry to.
                await RetryAsync(client, request, ct);
                return;
        }
    }

    /// <summary>
    /// <c>fleet.retry {allocationId}</c> → <c>{retaken, why, position?, freeSlots?, needSlots?}</c>: "Retry
    /// now" on a waiting hold of this daemon (FleetAllocations.RetryAsync). Not re-taking is an answer,
    /// not an error — <c>why</c> says <c>no-room</c> (the place is kept), <c>not-waiting</c>, … The
    /// window may retry any; a terminal only its own.
    /// </summary>
    private async Task RetryAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal!, ct); return; }
        var id = request.GetStringParam("allocationId");
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdChars) { await FailAsync(client, request, "bad-request", ct); return; }
        var hold = alloc.Holds.Get(id);
        if (hold is null) { await FailAsync(client, request, "not-found", ct); return; }
        var mine = hold.Spec.Holder is { } h && holder is not null && h.SameAs(holder)
            || holder is { Host: FleetHolder.LocalHost } && hold.BoundProcessId == holder.ProcessId;
        if (!mine && !byWindow) { await FailAsync(client, request, "not-yours", ct); return; }
        var outcome = await alloc.RetryAsync(id, ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new
        {
            retaken = outcome.Retaken,
            why = outcome.Why,
            position = outcome.Room?.Position,
            freeSlots = outcome.Room?.FreeSlots,
            needSlots = outcome.Room?.NeedSlots,
        }, ct);
    }

    /// <summary>
    /// <c>fleet.overuseReply {incident, action, note?}</c> → <c>{incident, stage, open}</c>: the answer to an over-use incident
    /// (FleetOveruse.Reply) or about a lease that looks stuck (FleetStuckLeases.Reply). About a run, its own terminal may
    /// answer, by the rule that lets it cancel the run (<see cref="IsCallersRun"/>), or the user's window; about a lease, its holder only.
    /// Their reply to an incident that has ended is accepted and changes nothing.
    /// </summary>
    private async Task OveruseReplyAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var (holder, byWindow, refusal) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal!, ct); return; }
        var by = holder is null ? "the user" : holder.Host == FleetHolder.LocalHost ? holder.Name ?? holder.ProcessId : holder.Host + "/" + holder.ProcessId;
        var (incident, action, note) = (request.GetStringParam("incident"), request.GetStringParam("action"), request.GetStringParam("note"));
        if (incident?.StartsWith(FleetStuckLeases.IncidentPrefix, StringComparison.Ordinal) == true)
        {
            var said = Allocations!.StuckLeases?.Reply(incident, action, note, by, holder) ?? new FleetOveruse.ReplyOutcome(false, "not-found");
            if (!said.Ok) await FailAsync(client, request, said.Reason switch { "not-found" => "no-incident", "not-yours" => "not-yours", _ => "bad-request" }, ct);
            else await client.ReplyAsync(request, new { incident, stage = said.Stage, open = said.Open }, ct);
            return;
        }
        if (Allocations!.Overuse is not { } overuse) { await FailAsync(client, request, "not-here", ct); return; }
        if (!byWindow && overuse.RunOf(incident) is { } about && !await IsCallersRunAsync(Allocations, about.Run, holder, ct).ConfigureAwait(false))
        {
            var whose = about.OwnerName is { Length: > 0 } name ? $"the terminal \"{name}\"" : "another terminal, or one BeagleTerm cannot trace";
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Refused: {whose} started that run; only it, or the user in the Fleet panel, may answer for it", new { reason = "not-yours" }, ct);
            return;
        }
        var outcome = overuse.Reply(incident, action, note, by);
        if (!outcome.Ok) { await FailAsync(client, request, outcome.Reason == "not-found" ? "no-incident" : "bad-request", ct); return; }
        await client.ReplyAsync(request, new { incident, stage = outcome.Stage, open = outcome.Open }, ct);
    }

    /// <summary>An unreserve-all is also sent on to the owner, where a reservation on another machine lives.</summary>
    private Task ForwardFromHereSilentlyAsync(ServerClient client, JsonRpcRequest request)
    {
        var pid = CallerIdentity.Of(client, request).ProcessId;
        if (pid is null) return Task.CompletedTask;
        // Not forgotten: a reservation asked for meanwhile is still the exit's to end, and ending none is harmless.
        return ForwardAsync("fleet.unreserve", new System.Text.Json.Nodes.JsonObject { ["all"] = true }, pid, _nameOf(pid),
            ForwardTimeout, CancellationToken.None);
    }

    /// <summary>Who is asking: a proven process, or (null holder, <c>byWindow</c>) the user's window.</summary>
    private (FleetHolder? Holder, bool ByWindow, string? Refusal) Asker(ServerClient client, JsonRpcRequest request)
    {
        var (holder, refusal) = HolderFor(client, request);
        if (holder is not null) return (holder, false, null);
        if (client.IsLocalWindow && request.GetParam("onBehalfOf") is null) return (null, true, null);
        return (null, false, refusal ?? "no-identity");
    }

    private async Task ReserveAsync(ServerClient client, JsonRpcRequest request, string machine, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal!, ct); return; }
        if (!alloc.Knows(machine)) { await FailAsync(client, request, "unknown", ct); return; }

        var kind = request.GetStringParam("kind") ?? "other";
        if (!FleetKinds.All.Contains(kind)) { await FailAsync(client, request, "bad-request", ct); return; }
        var queue = request.GetStringParam("queue");
        if (queue is not null && !FleetInventory.IsName(queue)) { await FailAsync(client, request, "bad-request", ct); return; }
        queue ??= kind is "agent" or "subagent" ? FleetAllocations.AgentsQueue : null;
        var cores = request.GetParam("cores") is { ValueKind: JsonValueKind.Number } c && c.TryGetDouble(out var cd) && cd > 0 && cd <= 1024 ? cd : (double?)null;
        var mem = request.GetParam("memMb") is { ValueKind: JsonValueKind.Number } m && m.TryGetInt64(out var md) && md > 0 ? md : (long?)null;
        var slots = GetIntParam(request, "slots") is int s and > 0 and <= 64 ? s : (int?)null;
        var session = request.GetStringParam("agentSession");
        if (session is not null && (session.Length > 128 || !TmanExec.IsPlainWord(session))) session = null;
        var who = holder ?? WindowHolder(client.Id);
        if (holder is { Host: FleetHolder.LocalHost } && session is not null) alloc.LearnSession(holder.ProcessId, session);

        var spec = new ReserveSpec(machine, queue, kind, cores, mem, slots,
            EventTypes.Bound(request.GetStringParam("reason"), 200), who, session,
            AgentLabel: EventTypes.Bound(request.GetStringParam("agentLabel") ?? who.Name, 64),
            Parent: EventTypes.Bound(request.GetStringParam("parent"), 128),
            Ttl: TtlOf(request));
#if STATEWALK_SEAMS
        StatewalkSeams.At("fleet.reserve.proven");
#endif
        var (hold, error) = alloc.Holds.Start(spec);
        if (hold is null) { await FailAsync(client, request, error ?? "failed", ct); return; }
#if STATEWALK_SEAMS
        StatewalkSeams.At("fleet.reserve.started");
#endif
        // As for a lease: the holder was proven live before the hold existed, and an exit in between ended every hold it
        // had, none yet. A reservation has no TTL of its own, so this one kept the machine's room until the daemon ended.
        // One that a window passed on for another host's terminal has nobody to answer to once that window is gone.
        var holderGone = holder is { Host: FleetHolder.LocalHost } ? !_isLive(holder.ProcessId) : client.DisconnectCleanupStarted;
        if (holderGone)
        {
            alloc.Holds.Release(hold.Id, holder is { Host: FleetHolder.LocalHost } ? "holder-exited" : "window-closed");
            await FailAsync(client, request, "no-identity", ct);
            return;
        }

        if (request.GetParam("wait") is { ValueKind: JsonValueKind.True })
        {
            var wait = ReserveWaitOf(request, MaxReserveWait) ?? MaxReserveWait;
            bool admitted;
            try { admitted = await alloc.Holds.WaitAdmittedAsync(hold, wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                // The caller went: a waiter nobody waits for gives its place up.
                alloc.Holds.Release(hold.Id, "cancelled");
                throw;
            }
            if (!admitted && hold.State == "ended")
            {
                await FailAsync(client, request, hold.EndedWhy is "refused" or "tman-ended" ? "refused" : "cancelled", ct);
                return;
            }
        }
        await client.ReplyAsync(request, new { allocation = FleetAggregator.HoldWire(hold, alloc.LocalMachine) }, ct);
    }

    private async Task UnreserveAsync(ServerClient client, JsonRpcRequest request, bool cancel, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal!, ct); return; }
        var force = request.GetStringParam("force") == "user" && byWindow;

        if (request.GetParam("all") is { ValueKind: JsonValueKind.True })
        {
            var who = holder ?? WindowHolder(client.Id);
            var released = alloc.Holds.ReleaseHolder(who, "released");
            await client.ReplyAsync(request, new { released = released.Select(h => FleetAggregator.HoldWire(h, alloc.LocalMachine)).ToList() }, ct);
            return;
        }
        var id = request.GetStringParam("allocationId");
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdChars) { await FailAsync(client, request, "bad-request", ct); return; }
        var hold = alloc.Holds.Get(id);
        if (hold is null) { await FailAsync(client, request, "not-found", ct); return; }

        var mine = hold.Spec.Holder is { } h && (holder is not null ? h.SameAs(holder) : h.SameAs(WindowHolder(client.Id)))
            || (holder is { Host: FleetHolder.LocalHost } && hold.BoundProcessId == holder.ProcessId);
        if (!mine)
        {
            if (byWindow && !force) { await FailAsync(client, request, "force-required", ct); return; }
            if (!byWindow) { await FailAsync(client, request, "not-yours", ct); return; }
        }
        var ended = alloc.Holds.Release(id, cancel ? (mine ? "cancelled" : "cancelled-by-user") : (mine ? "released" : "released-by-user"));
        if (ended is null) { await FailAsync(client, request, "not-found", ct); return; }
        if (cancel) AnnounceCancel(ended.Id, ended.Spec.Machine, ended.Spec.Kind, "beagleterm", byWindow);
        var wire = FleetAggregator.HoldWire(ended, alloc.LocalMachine);
        await client.ReplyAsync(request, cancel ? new { cancelled = wire } : new { released = new[] { wire } }, ct);
    }

    /// <summary>
    /// Cancels a tman run or hold on a machine (<c>tman kill &lt;id&gt; --reason …</c>, locally or
    /// over ssh), or a lease (the table's own release). The caller's own work is cancelled on its
    /// word; anything else only by the window with <c>force: "user"</c>.
    /// </summary>
    private async Task CancelAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var alloc = Allocations!;
        var (holder, byWindow, refusal) = Asker(client, request);
        if (holder is null && !byWindow) { await FailAsync(client, request, refusal!, ct); return; }
        var force = request.GetStringParam("force") == "user" && byWindow;
        var id = request.GetStringParam("allocationId");
        var machine = request.GetStringParam("machine");
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdChars) { await FailAsync(client, request, "bad-request", ct); return; }

        // A lease: the table decides, as fleet.release.
        if (_table?.Get(id) is { } lease)
        {
            if (holder is null && !force) { await FailAsync(client, request, "force-required", ct); return; }
            var (released, error) = _table.Release(id, holder, byUser: force);
            if (error is not null) { await FailAsync(client, request, error, ct); return; }
            AnnounceCancel(id, released!.Resource ?? released.Target, "e2e", "lease", byWindow);
            await client.ReplyAsync(request, new { cancelled = Wire(released, holder) }, ct);
            return;
        }

        if (string.IsNullOrEmpty(machine)) { await FailAsync(client, request, "bad-request", ct); return; }
        var poller = alloc.Poller(machine);
        if (poller is null) { await FailAsync(client, request, "unknown", ct); return; }
        var snapshot = alloc.Snapshot();
        var target = snapshot.Allocations.FirstOrDefault(a => a.Source == "tman" && a.Id == id
            && string.Equals(a.Machine, machine, StringComparison.OrdinalIgnoreCase));
        if (target is null) { await FailAsync(client, request, "not-found", ct); return; }

        var mine = await IsCallersRunAsync(alloc, target, holder, ct).ConfigureAwait(false);
        if (!mine)
        {
            if (byWindow && !force) { await FailAsync(client, request, "force-required", ct); return; }
            if (!byWindow) { await FailAsync(client, request, "not-yours", ct); return; }
        }
        if (!TmanExec.IsPlainWord(id)) { await FailAsync(client, request, "bad-request", ct); return; }
        var reason = byWindow ? "cancelled from BeagleTerm by user" : "cancelled from BeagleTerm by its agent";
        var result = await TmanExec.RunAsync(poller.Transport, ["kill", id, "--reason", reason], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        var verdict = result.Verdict(poller.Transport.ViaSsh);
        if (verdict != "ok") { await FailAsync(client, request, verdict, ct); return; }
        // tman says when the run had already ended (exit 3); a tree that survived the kill is a failure, not a missing run
        switch (TmanExec.KillOutcome(result.ExitCode))
        {
            case TmanKillOutcome.NotLive: await FailAsync(client, request, "not-found", ct); return;
            case TmanKillOutcome.Failed: await FailAsync(client, request, "failed", ct); return;
        }
        poller.Wake();
        AnnounceCancel(id, machine, target.Kind, "tman", byWindow);
        await client.ReplyAsync(request, new { cancelled = target }, ct);
    }

    private void AnnounceHold(FleetHold h, string what)
    {
        var type = what switch
        {
            "queued" => EventTypes.FleetWaiting,
            "admitted" => EventTypes.FleetAdmitted,
            "ended" => EventTypes.FleetEnded,
            _ => null, // a moved position is the snapshot's news, not the log's
        };
        if (type is null) return;
        var holder = h.Spec.Holder;
        var subjectPid = h.BoundProcessId ?? (holder is { Host: FleetHolder.LocalHost } ? holder.ProcessId : null);
        Bus?.Emit(type, subjectPid is null ? EventSubject.None : new EventSubject(subjectPid), new
        {
            allocationId = h.Id,
            machine = h.Spec.Machine,
            kind = h.Spec.Kind,
            state = h.State,
            queue = h.BookedQueue,
            program = h.Spec.Program,
            holderHost = holder?.Host,
            holderProcessId = holder?.Host == WindowHost ? null : holder?.ProcessId,
            position = h.Position,
            why = h.EndedWhy,
        });
    }

    private void AnnounceCancel(string id, string machine, string? kind, string source, bool byWindow) =>
        Bus?.Emit(EventTypes.FleetCancelled, EventSubject.None, new
        {
            allocationId = id,
            machine,
            kind,
            source,
            by = byWindow ? "user" : "agent",
        });

    private static TimeSpan? ReserveWaitOf(JsonRpcRequest request, TimeSpan max) =>
        request.GetParam("waitMs") is { ValueKind: JsonValueKind.Number } t && t.TryGetDouble(out var ms) && ms > 0 && !double.IsNaN(ms)
            ? TimeSpan.FromMilliseconds(Math.Min(ms, max.TotalMilliseconds))
            : null;
}
