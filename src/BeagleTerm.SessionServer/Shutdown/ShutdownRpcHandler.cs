using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// <c>server.announceShutdown</c>, <c>server.cancelShutdown</c>, <c>server.shutdownStatus</c> and
/// <c>server.shutdownPreview</c> (the dry run: what a stop or replace would end, asked before anyone asks for one): the wire of
/// <see cref="ShutdownPlanner"/> (docs/features/shutdown-alerts.md).
///
/// <para>
/// <b>Who may start or end a plan.</b> The user's window, and the daemon's own operator path (a CLI or script on
/// the host — <c>--stop-local</c>, <c>tman stop-daemon</c>, <c>bctl shutdown</c> from a shell that is not a
/// terminal of this daemon). A request that presents a terminal's process token is refused, and so is any
/// connection that has ever presented one: an agent must not be able to postpone, trigger or cancel the stop of the
/// server it runs under (AGENTS.md "Security requirements" 6). <c>server.shutdownStatus</c> is a read of facts the
/// agent was already told in its mailbox, and any authenticated client may make it; so is <c>server.shutdownPreview</c>,
/// which lists what <c>surface.list</c> / <c>process.list</c> already show.
/// </para>
/// </summary>
internal sealed class ShutdownRpcHandler : RpcHandlerBase
{
    internal const string Announce = "server.announceShutdown";
    internal const string Cancel = "server.cancelShutdown";
    internal const string Status = "server.shutdownStatus";
    internal const string PreviewMethod = "server.shutdownPreview";
    internal const string GoOn = "server.replaceWithoutText";

    private readonly ShutdownPlanner _planner;

    public ShutdownRpcHandler(ShutdownPlanner planner)
    {
        _planner = planner;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("server.announceShutdown", RpcWork.Plumbing, HandleAnnounce);
        Register("server.cancelShutdown", RpcWork.Plumbing, HandleCancel);
        Register("server.shutdownStatus", RpcWork.Plumbing, HandleStatus);
        Register("server.shutdownPreview", RpcWork.Plumbing, HandlePreview);
        Register("server.replaceWithoutText", RpcWork.Plumbing, HandleGoOn);
    }

    internal static bool Handles(string method) => method is Announce or Cancel or Status or PreviewMethod or GoOn;

    /// <summary>Why a request was refused, or null when it may act. Who the caller is comes from <see cref="CallerIdentity"/>, never from a claim.</summary>
    internal static string? WhyRefused(ServerClient client, JsonRpcRequest request, out string requestedBy)
    {
        var caller = CallerIdentity.Of(client, request);
        requestedBy = caller.IsWindow ? "window" : "operator";
        return caller.ProcessId is not null || client.IsProcessCaller
            ? "A terminal cannot start or cancel a shutdown: it is the user's (the window's) or the operator's decision"
            : null;
    }

    private static bool Flag(JsonRpcRequest request, string name)
        => request.GetParam(name) is { ValueKind: JsonValueKind.True };

    internal static TimeSpan? GraceOf(JsonRpcRequest request)
        => request.GetParam("graceSeconds") is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var s) && s >= 0 && double.IsFinite(s)
            ? TimeSpan.FromSeconds(Math.Min(s, ShutdownPlanner.MaxGrace.TotalSeconds))
            : null;

    /// <summary>
    /// <c>askAfterSeconds</c>: an until-idle plan the requester wants to hear back from once it has waited that long — the
    /// plan's view then says <c>overdue</c> and keeps waiting; what to do about it is the requester's question to ask.
    /// </summary>
    internal static TimeSpan? AskAfterOf(JsonRpcRequest request)
        => request.GetParam("askAfterSeconds") is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var s) && s > 0 && double.IsFinite(s)
            ? TimeSpan.FromSeconds(Math.Min(s, ShutdownPlanner.MaxGrace.TotalSeconds))
            : null;

    private async Task HandleAnnounce(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (WhyRefused(client, request, out var by) is { } refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "terminal-refused" }, ct);
            return;
        }
        var action = request.GetStringParam("action") ?? ShutdownPlanner.ActionStop;
        if (action is not (ShutdownPlanner.ActionStop or ShutdownPlanner.ActionReplace))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "action is 'stop' or 'replace'", new { reason = "bad-action" }, ct);
            return;
        }
        var announced = await _planner.AnnounceAsync(new ShutdownRequest(action,
            request.GetStringParam("reason") ?? "shutdown requested",
            GraceOf(request) ?? ShutdownPlanner.DefaultGrace,
            Flag(request, "whenIdle"), Flag(request, "immediately"),
            request.GetStringParam("replaceWith"), by, UntilIdle: Flag(request, "untilIdle"),
            LiveUpgrade: Flag(request, "liveUpgrade"), AskAfter: AskAfterOf(request), AskUnsaved: Flag(request, "askUnsaved"))
            { RequesterGone = () => !client.IsLiveHolder, Resumes = Flag(request, "resumes") }, ct);
        if (!request.IsNotification)
            await client.ReplyAsync(request, WithFlags(announced.Plan, announced.AlreadyPending), ct);
        // After the reply: the final step of a stop ends the run loop the reply is written through.
        if (announced.FinalStop is { } finalStop) await finalStop();
    }

    private async Task HandleCancel(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (WhyRefused(client, request, out var by) is { } refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "terminal-refused" }, ct);
            return;
        }
        var (cancelled, why, id) = _planner.Cancel(request.GetStringParam("id"), by, request.GetStringParam("reason"),
            notComing: Flag(request, "notComing"));
        if (!request.IsNotification)
            await client.ReplyAsync(request, new { cancelled, reason = why, id, instanceId = SessionServer.InstanceId }, ct);
    }

    /// <summary>
    /// The user's answer to a plan that asks (<c>plan.unsaved</c>): go on without the text of the shells in <c>processIds</c>, the ones
    /// the question named. <c>accepted: false</c> when that plan no longer asks.
    /// </summary>
    private async Task HandleGoOn(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (WhyRefused(client, request, out _) is { } refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "terminal-refused" }, ct);
            return;
        }
        string[] shells = request.GetParam("processIds") is { ValueKind: JsonValueKind.Array } ids
            ? [.. ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!)] : [];
        if (request.GetStringParam("id") is not { Length: > 0 } id || shells.Length == 0)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "id and processIds name the plan and its unsaved terminals", new { reason = "bad-answer" }, ct);
            return;
        }
        var accepted = await _planner.GoOnWithoutAsync(id, shells);
        if (!request.IsNotification)
            await client.ReplyAsync(request, new { accepted, plan = _planner.Current()?.Wire(), instanceId = SessionServer.InstanceId }, ct);
    }

    private async Task HandleStatus(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var plan = _planner.Current();
        await client.ReplyAsync(request, new
        {
            pending = plan is { State: ShutdownPlanner.StatePending },
            proceeding = plan is { State: ShutdownPlanner.StateProceeding },
            draining = plan?.Draining == true,
            plan = plan?.Wire(),
            instanceId = SessionServer.InstanceId,
        }, ct);
    }

    private async Task HandlePreview(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        // `liveUpgrade`: the requester will try the replace live — answer what that would cut off (LiveUpgradeReadiness).
        // `saveScreens`: also save what the shells it ends show, and say of each whether that is on disk. Not for a terminal's program:
        // the work is the server's own of each minute, but it is up to ten seconds of it.
        if (!Flag(request, "saveScreens"))
        {
            await client.ReplyAsync(request, _planner.Preview(Flag(request, "liveUpgrade")).Wire(), ct);
            return;
        }
        if (WhyRefused(client, request, out _) is { } refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "terminal-refused" }, ct);
            return;
        }
        await client.ReplyAsync(request, (await _planner.PreviewAndSaveAsync(Flag(request, "liveUpgrade"))).Wire(), ct);
    }

    private static object WithFlags(ShutdownPlanView plan, bool alreadyPending) => new
    {
        ok = true,
        alreadyPending,
        pending = plan.State == ShutdownPlanner.StatePending,
        proceeding = plan.State == ShutdownPlanner.StateProceeding,
        id = plan.Id,
        state = plan.State,
        deadline = plan.UntilIdle ? (long?)null : plan.Deadline,
        remainingMs = plan.UntilIdle ? (long?)null : plan.RemainingMs,
        whenIdle = plan.WhenIdle,
        untilIdle = plan.UntilIdle,
        draining = plan.Draining,
        liveUpgrade = plan.Live,
        moving = plan.Moving,
        working = plan.Working,
        needsInput = plan.NeedsInput,
        terminals = plan.Terminals.Select(t => t.Wire()).ToArray(),
        plan = plan.Wire(),
        instanceId = SessionServer.InstanceId,
    };
}
