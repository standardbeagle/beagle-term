using System.Text.Json;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// <c>mergedCleanup.list</c>, <c>mergedCleanup.undo</c> and <c>mergedCleanup.setting</c>: the wire of <see cref="MergedCleanup"/>
/// (<c>bctl branches cleanup</c>, the Fleet panel).
///
/// <para>
/// <b>Who may do what.</b> Any authenticated client may list. Bringing something back and the settings are the user's and the operator's:
/// a request that presents a terminal's token, or a connection that ever did, is refused.
/// </para>
/// </summary>
internal sealed class MergedCleanupRpcHandler : RpcHandlerBase
{
    internal const string ListMethod = "mergedCleanup.list";
    internal const string UndoMethod = "mergedCleanup.undo";
    internal const string SettingMethod = "mergedCleanup.setting";
    /// <summary>How many branches and records a list carries: what is due and what can't be proven first, and the newest records.</summary>
    internal const int MaxItems = 300, MaxRecords = 100;
    private const int MaxId = 200;

    private readonly BranchLedger _ledger;
    private MergedCleanup Duty => _ledger.Merged;

    public MergedCleanupRpcHandler(BranchLedger ledger)
    {
        _ledger = ledger;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("mergedCleanup.list", RpcWork.Plumbing, HandleListAsync);
        Register("mergedCleanup.undo", RpcWork.Plumbing, HandleUndoAsync);
        Register("mergedCleanup.setting", RpcWork.Plumbing, HandleSettingAsync);
    }

    private Dictionary<string, object?> Setting() => new()
    {
        ["mode"] = HostDuty.Wire(Duty.Mode), ["pinned"] = Duty.PinnedByEnvironment, ["limit"] = Duty.Limit, ["keepFiles"] = Duty.KeepFiles,
    };

    private Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var found = Duty.Found;
        return client.ReplyAsync(request, new Dictionary<string, object?>(Setting())
        {
            ["supported"] = true,
            ["counts"] = found.GroupBy(f => f.Verdict).ToDictionary(g => Wire(g.Key), g => g.Count()),
            ["items"] = found.OrderBy(f => f.Verdict switch { MergedVerdict.Due => 0, MergedVerdict.Unproven => 1, _ => 2 }).ThenBy(f => f.Branch, StringComparer.Ordinal).Take(MaxItems)
                .Select(f => new { repository = FolderOf(f.Repository), branch = f.Branch, tip = f.Tip, worktree = f.Worktree, verdict = Wire(f.Verdict), why = f.Why }),
            ["records"] = _ledger.Drops.Merged().Take(MaxRecords).Select(Wire),
            ["keptDays"] = BranchDrops.Kept.TotalDays,
        }, ct);
    }

    private static string FolderOf(string repository) => Path.GetFileName(repository) == ".git" ? Path.GetDirectoryName(repository)! : repository;

    private static string Wire(MergedVerdict verdict) => JsonNamingPolicy.CamelCase.ConvertName(verdict.ToString());

    private static object Wire(BranchDrop d) => new
    {
        id = d.Id,
        repository = FolderOf(d.Repository),
        branch = d.Branch,
        tip = d.Tip,
        worktree = d.Worktree,
        pushed = d.Pushed is not null,
        why = d.Reason,
        at = Ms(d.At),
        state = d.BroughtBackAt is not null ? "broughtBack" : d.GoneAt is null ? "going" : "gone",
        notPushedBack = d.NotPushedBack,
    };

    private static long Ms(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();

    private async Task HandleUndoAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefusedAsync(client, request, ct)) return;
        if (request.GetStringParam("id") is not { Length: > 0 and <= MaxId } id)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "id is the id of one clean-up, as the list gives it", new { reason = "bad-request" }, ct);
            return;
        }
        // Once begun it is ended, though the client leaves.
        var outcome = await _ledger.UndoAsync(id, CancellationToken.None).ConfigureAwait(false);
        var (text, reason) = outcome switch
        {
            BranchLedger.UndoOutcome.Done => ("", ""),
            BranchLedger.UndoOutcome.NotFound => ("There is no such clean-up on this host, or its repository is gone", "not-found"),
            BranchLedger.UndoOutcome.StillGoing => ("It is still being removed. Ask again in a few minutes", "in-use"),
            BranchLedger.UndoOutcome.Moved => ("There is a branch of that name at another commit", "in-use"),
            BranchLedger.UndoOutcome.FolderTaken => ("There is something else in its folder's place", "in-use"),
            _ => ("Git could not bring it back; the server's log says more", "failed"),
        };
        if (reason.Length > 0) await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, text, new { reason }, ct);
        else await client.ReplyAsync(request, new { record = _ledger.Drops.Merged().Where(d => d.Id == id).Select(Wire).FirstOrDefault() }, ct);
    }

    private async Task HandleSettingAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var wanted = request.GetStringParam("mode");
        var limit = request.GetParam("limit") is { ValueKind: not JsonValueKind.Null } l ? l : (JsonElement?)null;
        var keep = request.GetParam("keepFiles") is { ValueKind: not JsonValueKind.Null } k ? k : (JsonElement?)null;
        if (wanted is not null || limit is not null || keep is not null)
        {
            if (await RefusedAsync(client, request, ct)) return;
            var mode = HostDuty.ParseMode(wanted);
            var most = 0;
            var names = keep is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().Select(n => n.ValueKind == JsonValueKind.String ? n.GetString()!.Trim() : "").ToList() : null;
            if (wanted is not null && mode is null
                || limit is { } given && !(given.ValueKind == JsonValueKind.Number && given.TryGetInt32(out most) && most is >= 1 and <= MergedCleanup.MostLimit)
                || keep is not null && (names is null || names.Count > MergedCleanup.MaxKeepFiles || names.Any(n => n.Length is 0 or > MergedCleanup.MaxPattern || n.Any(char.IsControl) || n.Contains('/'))))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                    $"mode is off, report or auto; limit is a number from 1 to {MergedCleanup.MostLimit}; keepFiles is a list of file names, which may hold * and ?", new { reason = "bad-request" }, ct);
                return;
            }
            if (mode is { } m && !await Duty.SetModeAsync(m, ct).ConfigureAwait(false))
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"The server's environment sets {MergedCleanup.EnvVar}; change it there", new { reason = "pinned" }, ct);
                return;
            }
            if (most > 0) await Duty.SetLimitAsync(most, ct).ConfigureAwait(false);
            if (names is not null) await Duty.SetKeepFilesAsync(names, ct).ConfigureAwait(false);
        }
        await client.ReplyAsync(request, Setting(), ct);
    }

    private static async Task<bool> RefusedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (CallerIdentity.Of(client, request).ProcessId is null && !client.IsProcessCaller) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "A terminal cannot bring a branch back or change this setting: that is the user's or the operator's", new { reason = "terminal-refused" }, ct);
        return true;
    }
}
