using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// operation.* — ask how a started operation ended, wait for it, or cancel it, by id and from any
/// authenticated client. Nothing here depends on a selected pane or on being the process's owner.
///
/// <para>
/// <c>operation.wait</c> is a subscription with a timeout. It owns no stream, so it carries no
/// ordering key: held on a manager or process chain it would block the GUI's own <c>sm.exec</c>
/// or the process's input for as long as the wait lasts. The daemon's request heartbeat already
/// keeps a long wait alive on the wire.
/// </para>
/// </summary>
internal sealed class OperationRpcHandler : RpcHandlerBase
{
    internal static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaxWait = TimeSpan.FromHours(1);
    private static readonly TimeSpan CancelSettle = TimeSpan.FromSeconds(3);

    private const string AllOperations = "*";
    // Bound on one client's subscriptions: each is a dictionary entry that outlives the call.
    internal const int MaxSubscriptionsPerClient = 256;

    private readonly OperationStore _store;
    private readonly ProcessRpcHandler _processes;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    // clientId -> operation ids it asked to hear about ("*" = every operation).
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _subscriptions = new();

    public OperationRpcHandler(OperationStore store, ProcessRpcHandler processes,
        ConcurrentDictionary<string, ServerClient> clients)
    {
        _store = store;
        _processes = processes;
        _clients = clients;
        _store.Finished = PushFinished;
        Register("operation.subscribe", RpcWork.Plumbing, HandleSubscribe);
        Register("operation.get", RpcWork.Plumbing, HandleGet);
        Register("operation.list", RpcWork.Plumbing, HandleList);
        Register("operation.wait", RpcWork.Plumbing, HandleWait);
        Register("operation.cancel", RpcWork.Plumbing, HandleCancel);
        Register("operation.repaired", RpcWork.Plumbing, HandleRepaired);
    }

    /// <summary>The jobs and what is kept of their output, once wired (<see cref="SessionServer"/>).</summary>
    internal JobKeeper? Jobs { get; set; }

    private object Project(OperationStore.Operation op) => Project(op, Jobs?.Find(op.ResourceId) is { Ending: not null } job ? new
    {
        // How it ended, in the one list every job has (Jobs.JobEnding), and what became of its output.
        ending = JobEndings.Wire(job.Ending.Value),
        output = JobEndings.Wire(job.Phase),
        kept = job.Kept.Count > 0 ? new { directory = Jobs.KeptOf(job), files = job.Kept.Select(f => new { name = f.Name, bytes = f.Bytes }), leftOut = job.LeftOut } : null,
        problem = job.Problem,
    } : null);

    internal static object Project(OperationStore.Operation op, object? job) => new
    {
        job,
        operationId = op.Id,
        kind = op.Kind,
        processId = op.ResourceId,
        sessionManagerId = op.SessionManagerId,
        command = op.Command,
        state = op.State,
        done = op.IsDone,
        exitCode = op.ExitCode,
        // { outcome, cause, cancelledBy, alerts } once done: what a client renders, never re-decided from exitCode.
        outcome = op.Outcome?.Wire(),
        startedAt = op.StartedAt,
        finishedAt = op.FinishedAt,
        tail = op.Tail,
        // Why it ended, when the daemon ended it because its parent left (process.spawn {endWithParent}).
        endedWithParent = op.EndedWithParent,
        // A re-run after a server replace (Shutdown.OperationRelaunch): which run, and the first run's id.
        attempt = op.Attempt > 1 ? op.Attempt : (int?)null,
        restartedFrom = op.RestartedFrom,
        note = op.Cut?.Note ?? op.PendingNote ?? (op.Attempt > 1 ? Shutdown.OperationRelaunch.Note(op.Attempt) : null),
        // The server before this one stopped while it ran, and it was not run again (state "cut-off").
        cutOff = op.Cut is { } cut ? new { action = cut.Action, why = cut.Why, at = cut.At } : null,
    };

    private async Task<OperationStore.Operation?> ResolveAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken ct)
    {
        var id = request.GetStringParam("operationId");
        if (string.IsNullOrEmpty(id))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'operationId' parameter", ct);
            return null;
        }

        var op = Get(id);
        if (op is null && !request.IsNotification)
        {
            // Distinguishable from "still running": the record is gone (reaped, or the daemon restarted
            // and took the process with it). A client reconciling an unknown outcome needs that split.
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Operation '{id}' not found", new { operationId = id, reason = "not-found" }, ct);
        }
        return op;
    }

    /// <summary>The operation, or what is on record of its job when the operation itself is forgotten: after a restart, or some minutes.</summary>
    private OperationStore.Operation? Get(string id) => _store.Get(id)
        ?? (id.StartsWith("op-", StringComparison.Ordinal) && Jobs?.Find(id[3..]) is { State: not null } job ? OfJob(job) : null);

    private static OperationStore.Operation OfJob(JobRecord job)
    {
        var op = new OperationStore.Operation
        {
            Id = OperationStore.IdForProcess(job.ProcessId), Kind = "process", ResourceId = job.ProcessId, SessionManagerId = "",
            Command = job.Name, Cwd = job.Cwd, Launched = true, StartedAt = job.StartedAt.UtcDateTime,
            State = job.State!, ExitCode = job.ExitCode, Cut = job.Cut, FinishedAt = job.EndedAt?.UtcDateTime,
            NeverRan = job.Outcome?.Cause == ProgramNeverRan.Cause,
        };
        op.Done.TrySetResult();
        return op;
    }

    /// <summary>
    /// Somebody has repaired what made a job fail, or needs its output no more: what is kept of it goes. Refused while it runs, and while
    /// something of it can't be removed.
    /// </summary>
    private async Task HandleRepaired(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolveAsync(client, request, ct) is not { } op) return;
        switch (Jobs is null ? null : await Jobs.RepairedAsync(op.ResourceId))
        {
            case true:
                await client.ReplyAsync(request, new { operationId = op.Id, repaired = true }, ct);
                break;
            case null:
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"Nothing is kept of operation '{op.Id}'", new { operationId = op.Id, reason = "nothing-kept" }, ct);
                break;
            default:
                var problem = Jobs!.Find(op.ResourceId)?.Problem;
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    problem is null ? $"Operation '{op.Id}' has not ended yet" : $"Something of operation '{op.Id}' is left: {problem}",
                    new { operationId = op.Id, reason = problem is null ? "not-ended" : "not-removed" }, ct);
                break;
        }
    }

    private async Task HandleGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolveAsync(client, request, ct) is not { } op || request.IsNotification) return;
        await client.WriteResponseAsync(request.Id, Project(op), ct);
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var runningOnly = request.GetParam("runningOnly") is { ValueKind: JsonValueKind.True };
        var unrepaired = request.GetParam("unrepaired") is { ValueKind: JsonValueKind.True };
        await client.WriteResponseAsync(request.Id, new
        {
            // Said back: a server from before this was asked lists them all, and the caller must be able to tell.
            unrepaired = unrepaired ? true : (bool?)null,
            operations = (unrepaired ? Unrepaired() : _store.List(runningOnly)).Select(op => Project(op)).ToArray(),
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    /// <summary>The jobs that failed and that nobody has marked as repaired, and those that left something: the newest first.</summary>
    private IEnumerable<OperationStore.Operation> Unrepaired() =>
        (Jobs?.Unrepaired ?? []).Select(job => _store.Get(OperationStore.IdForProcess(job.ProcessId)) ?? OfJob(job));

    private async Task HandleWait(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolveAsync(client, request, ct) is not { } op || request.IsNotification) return;

        var timeout = GetIntParam(request, "timeoutMs") is int ms and >= 0
            ? TimeSpan.FromMilliseconds(Math.Min(ms, MaxWait.TotalMilliseconds))
            : DefaultWait;

        op = await _store.WaitForEndAsync(op, timeout, ct);
        await client.WriteResponseAsync(request.Id, Project(op), ct);
    }

    /// <summary>
    /// Any authenticated client, not only a process's owner, can ask to be told when an operation
    /// ends: <c>operation.finished</c> carries the same projection as <c>operation.get</c>. Omit
    /// <c>operationId</c> to hear about every operation. An already-finished operation is answered
    /// in the reply (and not pushed again), so subscribe-then-get has no gap to fall into.
    /// </summary>
    private async Task HandleSubscribe(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("operationId");
        var key = string.IsNullOrEmpty(id) ? AllOperations : id;

        OperationStore.Operation? op = null;
        if (key != AllOperations)
        {
            op = Get(key);
            if (op is null)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"Operation '{key}' not found", new { operationId = key, reason = "not-found" }, ct);
                return;
            }
        }

        var mine = _subscriptions.GetOrAdd(client.Id, _ => new ConcurrentDictionary<string, byte>());
        if (mine.Count >= MaxSubscriptionsPerClient && !mine.ContainsKey(key))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Too many operation subscriptions", new { reason = "limit" }, ct);
            return;
        }

        // A finished operation is never pushed, so there is nothing to register for it.
        // Under the run's own id: an old id a replace's re-run answers for is pushed when the NEW run ends.
        if (op is null || !op.IsDone) mine[op?.Id ?? key] = 0;

        await client.ReplyAsync(request, new
        {
            subscribed = op is null || !op.IsDone,
            operation = op is null ? null : Project(op),
        }, ct);
    }

    private void PushFinished(OperationStore.Operation op)
    {
        Bus?.Emit(Events.EventTypes.OperationFinished,
            new Events.EventSubject(ProcessId: op.ResourceId, SessionManagerId: op.SessionManagerId),
            new { operationId = op.Id, state = op.State, exitCode = op.ExitCode, outcome = op.Outcome?.Wire() });
        // One that ran here reports its own exit (ProcessRpcHandler.RetireExited); nobody else speaks for one a stop cut off.
        if (op is { State: OperationStore.States.CutOff, ReportTo: { } parent }) _processes.ReportCutOff(op, parent);
        string? notification = null;
        foreach (var (clientId, wanted) in _subscriptions)
        {
            // By an id from before a server replace too: it was subscribed to while nobody knew yet what became of it.
            if (!wanted.ContainsKey(AllOperations) && !wanted.ContainsKey(op.Id) && !op.PriorIds.Any(wanted.ContainsKey)) continue;
            // A one-shot subscription ends with the operation.
            wanted.TryRemove(op.Id, out _);
            foreach (var prior in op.PriorIds) wanted.TryRemove(prior, out _);
            if (!_clients.TryGetValue(clientId, out var client)) continue;

            notification ??= JsonRpcProtocol.SerializeNotification("operation.finished", Project(op));
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        }
    }

    /// <summary>The daemon's event bus, once wired (<see cref="SessionServer"/>); null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    /// <summary>A disconnecting client's subscriptions end with it; the operations themselves do not.</summary>
    public void CleanupClient(string clientId) => _subscriptions.TryRemove(clientId, out _);

    private async Task HandleCancel(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ResolveAsync(client, request, ct) is not { } op) return;

        // Cancelling something already over is not an error: the caller wanted it stopped, and it is.
        if (op.IsDone)
        {
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, Project(op), ct);
            return;
        }

        if (op.State == OperationStore.States.Pending)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Operation '{op.Id}' is not settled yet: {op.PendingNote} Try again in a moment.", new { operationId = op.Id, reason = "pending" }, ct);
            return;
        }

        if (!_processes.TryGetLiveProcess(op.ResourceId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Operation '{op.Id}' is no longer running", new { operationId = op.Id, reason = "not-running" }, ct);
            return;
        }

        // Same rule as process.kill: a process another client is attached to is not this caller's to
        // end without naming that holder. A CLI must not stop a shell a GUI is typing into by accident.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, managed, ct)) return;

        _store.RequestCancel(op.Id);
        await managed.TerminateAsync();
        // The exit is reported by the read loop, a moment after the process dies. Give it that moment so
        // the reply says "cancelled" rather than "running"; a slow reporter just returns the live state.
        await _store.WaitAsync(op, CancelSettle, ct);

        await client.ReplyAsync(request, Project(op), ct);
    }
}
