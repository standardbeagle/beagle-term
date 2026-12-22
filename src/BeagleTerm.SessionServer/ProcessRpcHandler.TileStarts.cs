using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>The spawn's side of <see cref="TileStarts"/>: start, wait for whoever is starting it, or answer with what there is.</summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>What each tile was started as.</summary>
    internal TileStarts TileStarts { get; } = new();

    private const string StartNotSaved =
        "Not started: this host could not save a record of it, so nobody could tell later whether it ran. Its disk may be full. Free some space, then start it again.";

    private async Task StartOnceAsync(ServerClient client, JsonRpcRequest request, string? continueOf,
        Func<TileStarts.Start?, Task> start, CancellationToken ct)
    {
        var usePty = request.GetParam("usePty") is not { ValueKind: System.Text.Json.JsonValueKind.False };
        var keys = TileStarts.KeysOf(request, continueOf, usePty);
        if (keys.Count == 0)
        {
            await start(null);
            return;
        }
        var argv = TileStarts.DigestOf(request.GetStringParam("command"), ArgsOf(request));
        while (true)
        {
            var claim = TileStarts.Take(keys, argv);
            if (claim.Mine is { } mine)
            {
                try
                {
#if STATEWALK_SEAMS
                    StatewalkSeams.At("process.spawn.claimed");
#endif
                    await start(mine);
                }
                finally { mine.Finish(abandoned: ct.IsCancellationRequested); }
                return;
            }
            if (claim.Current is { } current)
            {
                await ReplyAlreadyStartedAsync(client, request, current, ct);
                return;
            }
            var other = claim.Other!;
            if (await TileStarts.WaitAsync(other, ct) != TileStarts.Outcome.Failed) continue;
            var (reason, why, message) = other.Refusal ?? ("start-failed", null, "The terminal did not start");
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new
            {
                reason,
                why,
                respawnId = reason == "slot-cancelled" ? RefusedSpawns.Remember(client.Id, request.Params) : null,
            }, ct);
            return;
        }
    }

    private static string[]? ArgsOf(JsonRpcRequest request) =>
        request.GetParam("args") is { ValueKind: System.Text.Json.JsonValueKind.Array } args
            ? args.EnumerateArray().Where(a => a.ValueKind == System.Text.Json.JsonValueKind.String).Select(a => a.GetString()!).ToArray()
            : null;

    /// <summary>The daemon a process went with; null when its end was seen, or is just being noted by this one.</summary>
    private string? LostWith(TileStarts.Started s) => s.Lost && s.Instance != TileStarts.Instance ? s.Instance : null;

    /// <summary>
    /// The tile has its process: the window attaches to it (<c>existing</c>), or shows that it ended (<c>ended</c>). It is not
    /// attached here: who may hold it is <c>process.attach</c>'s to decide.
    /// </summary>
    private async Task ReplyAlreadyStartedAsync(ServerClient client, JsonRpcRequest request, TileStarts.Started current, CancellationToken ct)
    {
        TryGetLiveProcess(current.ProcessId, out var managed);
        ServerLog.Log($"process.spawn: already started as {current.ProcessId}{(managed is null ? " (ended)" : "")}; given to {client.Id}");
        if (request.IsNotification) return;
        await client.WriteResponseAsync(request.Id, new
        {
            processId = current.ProcessId,
            pid = managed?.Model.Pid ?? 0,
            sessionManagerId = managed?.Model.SessionManagerId ?? request.GetStringParam("sessionManagerId"),
            command = managed?.Model.Command,
            args = managed?.Model.Args,
            cwd = managed?.LaunchCwd,
            repo = managed?.LaunchCwd is { } cwd ? ReadRepo(cwd) : null,
            existing = true,
            // Lost: it went with a server that stopped, so the window offers the tile's restart rather than call it finished.
            ended = managed is null ? new { exitCode = current.ExitCode, lostWith = LostWith(current) } : null,
        }, ct);
    }
}
