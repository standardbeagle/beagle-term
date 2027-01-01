using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>
/// <c>cleanup.list</c>, <c>cleanup.run</c>, <c>cleanup.undo</c> and <c>cleanup.setting</c>: the wire of <see cref="DiskCleanup"/>
/// (<c>bctl cleanup</c>, the <c>cleanup_list</c> MCP tool, the Fleet panel).
///
/// <para>
/// <b>Who may do what.</b> Any authenticated client may list. Running a pass, putting a transcript back and the settings are the user's
/// and the operator's: a request that presents a terminal's token, or a connection that ever did, is refused.
/// </para>
/// </summary>
internal sealed class CleanupRpcHandler : RpcHandlerBase
{
    internal const string ListMethod = "cleanup.list";
    internal const string RunMethod = "cleanup.run";
    internal const string UndoMethod = "cleanup.undo";
    internal const string SettingMethod = "cleanup.setting";
    internal const int MaxName = 4096;
    /// <summary>How many things and records a list carries: what is due and what can't be proven first, and the newest records.</summary>
    internal const int MaxItems = 300, MaxRecords = 100;
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(40);

    private readonly DiskCleanup? _duty;

    /// <param name="duty">Null where nothing is cleaned up: no <c>/proc</c>, or not the host's main server. Every method says so.</param>
    public CleanupRpcHandler(DiskCleanup? duty)
    {
        _duty = duty;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("cleanup.list", RpcWork.Plumbing, HandleListAsync);
        Register("cleanup.run", RpcWork.Plumbing, HandleRunAsync);
        Register("cleanup.undo", RpcWork.Plumbing, HandleUndoAsync);
        Register("cleanup.setting", RpcWork.Plumbing, HandleSettingAsync);
    }

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await client.ReplyAsync(request, new { supported = false }, ct); return; }
        var fresh = request.GetParam("fresh") is { ValueKind: JsonValueKind.True };
        var looking = _duty.LookAsync(fresh, CancellationToken.None);
        var look = await WithinAsync(looking, ct).ConfigureAwait(false) ? await looking.ConfigureAwait(false) : null;
        var (items, settings) = (look?.Items ?? [], _duty.Settings);
        // For one path: what is made of it, or of what is in it or around it.
        if (request.GetStringParam("path") is { Length: > 0 and <= MaxName } named && RepoPaths.RealPath(named) is var path)
            items = [.. items.Where(i => i.Path == path || i.Path.StartsWith(path + "/", StringComparison.Ordinal) || path.StartsWith(i.Path + "/", StringComparison.Ordinal))];
        await client.ReplyAsync(request, new
        {
            supported = true,
            goesOn = look is null,
            problem = look?.Problem,
            mode = HostDuty.Wire(_duty.Mode),
            pinned = _duty.PinnedByEnvironment,
            limit = _duty.Limit,
            at = look?.At.ToUnixTimeMilliseconds(),
            unread = look?.Unread ?? 0,
            originalHours = settings.OriginalKept.TotalHours,
            counts = items.GroupBy(i => i.Verdict).ToDictionary(g => Wire(g.Key), g => g.Count()),
            dueByAge = items.Count(i => i.Verdict == CleanupVerdict.Due && i.ByAge),
            dueBytes = items.Where(i => i.Verdict == CleanupVerdict.Due).Sum(i => i.Bytes),
            items = items.OrderBy(i => Order(i.Verdict)).ThenByDescending(i => i.Bytes).Take(MaxItems)
                .Select(i => new { kind = Wire(i.Kind), path = i.Path, verdict = Wire(i.Verdict), why = i.Why, bytes = i.Bytes, byAge = i.ByAge }),
            records = _duty.Records.TakeLast(MaxRecords).Select(Wire),
            freed = _duty.Total,
            hours = _duty.Hours,
        }, ct);
    }

    private static int Order(CleanupVerdict verdict) => verdict switch { CleanupVerdict.Due => 0, CleanupVerdict.Unproven => 1, CleanupVerdict.Stays => 2, _ => 3 };

    private static string Wire<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static object Wire(CleanupRecord r) => new
    {
        id = r.Id,
        kind = Wire(r.Kind),
        path = r.Path,
        state = Wire(r.State),
        at = r.At.ToUnixTimeMilliseconds(),
        changedAt = r.ChangedAt.ToUnixTimeMilliseconds(),
        why = r.Why,
        bytes = r.Bytes,
        problem = r.Problem,
    };

    /// <summary>Whether it is done within the time an answer may take. If not it goes on, and a failure of it is logged.</summary>
    private static async Task<bool> WithinAsync(Task work, CancellationToken ct)
    {
        if (await Task.WhenAny(work, Task.Delay(AnswerWithin, ct)).ConfigureAwait(false) == work) return true;
        _ = work.ContinueWith(static t => ServerLog.Log($"cleanup: a pass failed: {t.Exception!.InnerException?.GetType().Name}", "cleanup"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return false;
    }

    private async Task HandleRunAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        if (await RefusedAsync(client, request, ct)) return;
        // The pass goes on when the client leaves or the answer can wait no longer.
        var pass = _duty.RunNowAsync(CancellationToken.None);
        var ended = await WithinAsync(pass, ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new { done = ended ? (await pass.ConfigureAwait(false)).Select(Wire) : [], goesOn = !ended }, ct);
    }

    private async Task HandleUndoAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_duty is null) { await ReplyUnsupportedAsync(client, request, ct); return; }
        if (await RefusedAsync(client, request, ct)) return;
        if (request.GetStringParam("name") is not { Length: > 0 and <= MaxName } name)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "name is the clean-up's id, the transcript's path or its thread's id", new { reason = "bad-request" }, ct);
            return;
        }
        var undo = _duty.UndoAsync(name, CancellationToken.None);
        try
        {
            var ended = await WithinAsync(undo, ct).ConfigureAwait(false);
            await client.ReplyAsync(request, new { record = ended ? Wire(await undo.ConfigureAwait(false)) : null, goesOn = !ended }, ct);
        }
        catch (CleanupRefusedException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"It was not put back: {ex.Message}", new { reason = ex.Reason }, ct);
        }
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
                || limit is { ValueKind: not JsonValueKind.Null } l && !(l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out most) && most is >= 1 and <= DiskCleanup.MostLimit))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"mode is off, report or auto; limit is a number from 1 to {DiskCleanup.MostLimit}", new { reason = "bad-request" }, ct);
                return;
            }
            if (mode is { } m && !await _duty.SetModeAsync(m, ct).ConfigureAwait(false))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"The server's environment sets {DiskCleanup.EnvVar}; change it there", new { reason = "pinned" }, ct);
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
            "A terminal cannot clean up, put something back or change this setting: that is the user's or the operator's", new { reason = "terminal-refused" }, ct);
        return true;
    }

    private static Task ReplyUnsupportedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "Disks are cleaned up only by the main server of a Linux host (WSL and SSH included)", new { reason = "unsupported" }, ct);
}
