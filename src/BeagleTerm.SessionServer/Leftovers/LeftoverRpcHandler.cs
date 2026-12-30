using System.Text.Json;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Leftovers;

/// <summary>
/// <c>leftover.list</c>, <c>leftover.reap</c> and <c>leftover.mode</c>: the wire of <see cref="LeftoverWatch"/>
/// (<c>bctl procs leftover</c>, the <c>leftover_list</c> / <c>leftover_reap</c> MCP tools).
///
/// <para>
/// <b>Who may do what.</b> Any authenticated client may list, and may end the CLEAR leftovers — what the daemon would end
/// by itself in auto mode. Naming pids (which may be of detached work) and changing the mode are the user's and the
/// operator's: a request that presents a terminal's token, or a connection that ever did, is refused, so an agent can
/// neither end work that was meant to outlive its owner nor switch the watch off. Live work and what is unproven is refused to everyone.
/// </para>
/// </summary>
internal sealed class LeftoverRpcHandler : RpcHandlerBase
{
    internal const string ListMethod = "leftover.list";
    internal const string ReapMethod = "leftover.reap";
    internal const string ModeMethod = "leftover.mode";
    internal const int MaxPids = 256;

    private readonly LeftoverWatch? _watch;

    /// <param name="watch">Null on a host where the watch cannot run (no <c>/proc</c>): every method says so.</param>
    public LeftoverRpcHandler(LeftoverWatch? watch)
    {
        _watch = watch;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("leftover.list", RpcWork.Plumbing, HandleListAsync);
        Register("leftover.reap", RpcWork.Plumbing, HandleReapAsync);
        Register("leftover.mode", RpcWork.Plumbing, HandleModeAsync);
    }

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_watch is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        var list = await Task.Run(_watch.List, ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new
        {
            supported = true,
            mode = HostDuty.Wire(_watch.Mode),
            pinned = _watch.PinnedByEnvironment,
            leftovers = list,
            ended = _watch.Ended,
        }, ct);
    }

    private async Task HandleReapAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_watch is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        List<int>? pids = null;
        if (request.GetParam("pids") is { ValueKind: JsonValueKind.Array } arr)
        {
            if (FromTerminal(client, request))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "A terminal may end only the clear leftovers; naming processes is the user's or the operator's decision",
                    new { reason = "terminal-refused" }, ct);
                return;
            }
            pids = [];
            foreach (var e in arr.EnumerateArray().Take(MaxPids))
                if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var pid) && pid > 1) pids.Add(pid);
            // Never "all of them": that is asked by naming none.
            if (pids.Count == 0 || pids.Count != arr.GetArrayLength())
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"pids is a list of 1 to {MaxPids} process ids",
                    new { reason = "bad-pids" }, ct);
                return;
            }
        }
        var (reaped, skipped) = await _watch.ReapNowAsync(pids, ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new { reaped, skipped }, ct);
    }

    private async Task HandleModeAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_watch is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        if (request.GetStringParam("set") is { } wanted)
        {
            if (FromTerminal(client, request))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    "A terminal cannot change the leftover setting: it is the user's or the operator's", new { reason = "terminal-refused" }, ct);
                return;
            }
            if (HostDuty.ParseMode(wanted) is not { } mode)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "mode is off, report or auto", new { reason = "bad-mode" }, ct);
                return;
            }
            if (!await _watch.SetModeAsync(mode, ct).ConfigureAwait(false))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"The server's environment sets {LeftoverWatch.EnvVar}; change it there", new { reason = "pinned" }, ct);
                return;
            }
        }
        await client.ReplyAsync(request, new { mode = HostDuty.Wire(_watch.Mode), pinned = _watch.PinnedByEnvironment }, ct);
    }

    private static bool FromTerminal(ServerClient client, JsonRpcRequest request) =>
        CallerIdentity.Of(client, request).ProcessId is not null || client.IsProcessCaller;

    private static Task ReplyUnsupportedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "Leftover processes are watched only on Linux hosts (WSL and SSH included)", new { reason = "unsupported" }, ct);
}
