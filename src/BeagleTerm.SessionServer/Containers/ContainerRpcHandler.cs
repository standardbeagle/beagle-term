using System.Text.Json;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Containers;

/// <summary>
/// <c>container.list</c>, <c>container.start</c>, <c>container.stopIdle</c> and <c>container.setting</c>: the wire of
/// <see cref="ContainerIdleStop"/> (<c>bctl containers</c>, the <c>container_list</c> / <c>container_start</c> MCP tools, the
/// Fleet panel).
///
/// <para>
/// <b>Who may do what.</b> Any authenticated client may list, and may start again what this duty stopped, by its name; no
/// other container can be named. Stopping now and the settings are the user's and the operator's: a request that presents a
/// terminal's token, or a connection that ever did, is refused.
/// </para>
/// </summary>
internal sealed class ContainerRpcHandler : RpcHandlerBase
{
    internal const string ListMethod = "container.list";
    internal const string StartMethod = "container.start";
    internal const string StopIdleMethod = "container.stopIdle";
    internal const string SettingMethod = "container.setting";
    internal const int MaxName = 256;
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(40);

    /// <summary>How many of the stops a list carries, the newest.</summary>
    internal const int MaxListed = 100;

    private readonly ContainerIdleStop? _duty;

    /// <param name="duty">Null on a host where a container's use can't be seen (no <c>/proc</c>): every method says so.</param>
    public ContainerRpcHandler(ContainerIdleStop? duty)
    {
        _duty = duty;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("container.list", RpcWork.Plumbing, HandleListAsync);
        Register("container.start", RpcWork.Plumbing, HandleStartAsync);
        Register("container.stopIdle", RpcWork.Plumbing, HandleStopIdleAsync);
        Register("container.setting", RpcWork.Plumbing, HandleSettingAsync);
    }

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await client.ReplyAsync(request, new { supported = false }, ct); return; }
        var look = await _duty.LookAsync(ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new
        {
            supported = true,
            installed = look.Installed,
            problem = look.Problem,
            mode = HostDuty.Wire(_duty.Mode),
            pinned = _duty.PinnedByEnvironment,
            limit = _duty.Limit,
            idleMinutes = _duty.IdleFor.TotalMinutes,
            at = look.At.ToUnixTimeMilliseconds(),
            groups = look.Rows,
            stops = _duty.Stops.TakeLast(MaxListed).Select(Wire),
        }, ct);
    }

    private static object Wire(ContainerStop s) => new
    {
        id = s.Id,
        group = s.Group,
        state = JsonNamingPolicy.CamelCase.ConvertName(s.State.ToString()),
        at = s.At.ToUnixTimeMilliseconds(),
        changedAt = s.ChangedAt.ToUnixTimeMilliseconds(),
        containers = s.Containers.Select(c => c.Name),
        idleMinutes = s.IdleMinutes,
        why = s.Why,
        problem = s.Problem,
    };

    private async Task HandleStartAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        if (request.GetStringParam("name") is not { Length: > 0 and <= MaxName } name)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "name is the container or compose project to start", new { reason = "bad-request" }, ct);
            return;
        }
        if (await _duty.StartAsync(name, ct).ConfigureAwait(false) is not { } started)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "This server stopped no container or project of that name", new { reason = "not-found" }, ct);
            return;
        }
        if (started.Problem is { } problem)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, $"It could not be started: {problem}", new { reason = "failed" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { group = started.Stop.Group, containers = started.Stop.Containers.Select(c => c.Name), ready = started.Ready }, ct);
    }

    private async Task HandleStopIdleAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        if (await RefusedAsync(client, request, ct)) return;
        // The pass goes on when the client leaves or the answer can wait no longer: half a pass helps nobody.
        var pass = _duty.StopDueNowAsync(CancellationToken.None);
        if (await Task.WhenAny(pass, Task.Delay(AnswerWithin, ct)).ConfigureAwait(false) != pass)
        {
            _ = pass.ContinueWith(static t => ServerLog.Log($"containers: a pass failed: {t.Exception!.InnerException?.GetType().Name}", "containers"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await client.ReplyAsync(request, new { stopped = Array.Empty<object>(), goesOn = true }, ct);
            return;
        }
        await client.ReplyAsync(request, new { stopped = (await pass.ConfigureAwait(false)).Select(Wire), goesOn = false }, ct);
    }

    private async Task HandleSettingAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        var wanted = request.GetStringParam("mode");
        var limit = request.GetParam("limit");
        if (wanted is not null || limit is { ValueKind: not JsonValueKind.Null })
        {
            if (await RefusedAsync(client, request, ct)) return;
            var mode = HostDuty.ParseMode(wanted);
            var most = 0;
            if (wanted is not null && mode is null
                || limit is { ValueKind: not JsonValueKind.Null } l && !(l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out most) && most is >= 1 and <= ContainerIdleStop.MostLimit))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"mode is off, report or auto; limit is a number from 1 to {ContainerIdleStop.MostLimit}", new { reason = "bad-request" }, ct);
                return;
            }
            if (mode is { } m && !await _duty.SetModeAsync(m, ct).ConfigureAwait(false))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"The server's environment sets {ContainerIdleStop.EnvVar}; change it there", new { reason = "pinned" }, ct);
                return;
            }
            if (most > 0) await _duty.SetLimitAsync(most, ct).ConfigureAwait(false);
        }
        await client.ReplyAsync(request, new { mode = HostDuty.Wire(_duty.Mode), pinned = _duty.PinnedByEnvironment, limit = _duty.Limit }, ct);
    }

    private static async Task<bool> RefusedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (CallerIdentity.Of(client, request).ProcessId is null && !client.IsProcessCaller) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "A terminal cannot stop containers or change this setting: that is the user's or the operator's", new { reason = "terminal-refused" }, ct);
        return true;
    }

    private static Task ReplyUnsupportedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "Containers are stopped and started only on Linux hosts (WSL and SSH included)", new { reason = "unsupported" }, ct);
}
