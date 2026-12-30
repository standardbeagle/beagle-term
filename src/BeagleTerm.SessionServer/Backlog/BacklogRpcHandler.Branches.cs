using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The branches of a project (docs/design/backlog/DESIGN.md §11):
/// <c>backlog.branches {project}</c> → <c>{project, at, problem?, branches, dropped}</c>, looked at now; a branch's <c>target</c> is what its commits are counted against, null for the default;
/// <c>backlog.mergeBranch {project, branch}</c> → <c>{item}</c>, the item that brings it to main, first in the queue;
/// <c>backlog.settleBranches {project}</c> → <c>{item, already}</c>, the one item that settles all that is left over;
/// <c>backlog.dropBranch {project, branch, tip, reason}</c> → <c>{drop, later}</c>, where <c>tip</c> is the commit the caller saw.
/// </summary>
internal sealed partial class BacklogRpcHandler
{
    /// <summary>The name of a terminal, for the record of who dropped a branch.</summary>
    internal Func<string, string?> NameOfTerminal { get; set; } = _ => null;

    private async Task HandleBranches(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await BranchProjectAsync(client, request, ct) is not { } project) return;
        var seen = await Service.FollowBranchesAsync(project.Key, project.Name, ct).ConfigureAwait(false)
            ?? await Service.Branches!.LookAsync(project.Key, ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new
        {
            project = project.Key,
            at = Ms(seen.At),
            problem = seen.Problem,
            branches = seen.NotOnMain.Select(BranchWire).ToArray(),
            dropped = Service.Branches!.Drops.List().Where(d => d.Project == project.Key).Select(DropWire).ToArray(),
        }, ct);
    }

    private async Task HandleMergeBranch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await BranchProjectAsync(client, request, ct) is not { } project) return;
        if (await SeenBranchAsync(client, request, project, ct) is not { } work) return;
        var (outcome, item) = Service.SettleBranch(project.Key, project.Name, work, byUser: true);
        if (item is not null) await client.ReplyAsync(request, new { item = Wire(item), already = outcome == BacklogService.Outcome.Duplicate }, ct);
        else await RefuseOutcomeAsync(client, request, outcome, ct);
    }

    private async Task HandleSettleBranches(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await BranchProjectAsync(client, request, ct) is not { } project) return;
        if (!await HasLeftoversAsync(client, request, project.Key, ct)) return;
        var (outcome, item) = Service.SettleBranches(project.Key, project.Name);
        if (item is not null) await client.ReplyAsync(request, new { item = Wire(item), already = outcome == BacklogService.Outcome.Duplicate }, ct);
        else await RefuseOutcomeAsync(client, request, outcome, ct);
    }

    /// <summary>Whether the project has old branches to settle, or may have where not all could be read; refused when it has none.</summary>
    private async Task<bool> HasLeftoversAsync(ServerClient client, JsonRpcRequest request, string project, CancellationToken ct)
    {
        if (Service.Branches is not { } ledger)
        {
            await RefuseAsync(client, request, "This server does not follow branches", "bad-request", ct);
            return false;
        }
        var seen = await ledger.LookAsync(project, ct).ConfigureAwait(false);
        if (seen.Problem is not null || seen.Leftovers.Any()) return true;
        await RefuseAsync(client, request, "No old branch is left over in this project", "no-leftovers", ct);
        return false;
    }

    private static Task RefuseSecondSettlerAsync(ServerClient client, JsonRpcRequest request, BacklogItem under, CancellationToken ct) =>
        RefuseAsync(client, request, $"The backlog has an item that settles this project's old branches already: {under.Id}", "duplicate", ct);

    private async Task HandleDropBranch(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await BranchProjectAsync(client, request, ct) is not { } project) return;
        client.TryDeclareWindow(request);
        var reason = Clean(request.GetStringParam("reason"), BranchLedger.MaxReason);
        if (string.IsNullOrWhiteSpace(reason))
        {
            await RefuseAsync(client, request, "Say why the work is not wanted", "bad-request", ct);
            return;
        }
        if (await SeenBranchAsync(client, request, project, ct) is not { } work) return;
        var tip = request.GetStringParam("tip") ?? "";
        // The start of a commit's name is enough where a person types it.
        if (tip.Length < 7 || !work.Facts.Tip.StartsWith(tip, StringComparison.Ordinal))
        {
            await RefuseAsync(client, request, "The branch has moved on since you looked at it", "changed", ct);
            return;
        }
        var caller = CallerIdentity.Of(client, request).ProcessId;
        var by = client.IsWindow ? "the user" : caller is null ? "a program" : NameOfTerminal(caller) ?? "an agent";
        var (outcome, drop) = await Service.Branches!.DropAsync(project.Key, work.Facts.Name, work.Facts.Tip, reason, by, caller, ct).ConfigureAwait(false);
        if (outcome is BranchLedger.DropOutcome.Done or BranchLedger.DropOutcome.Later)
        {
            await client.ReplyAsync(request, new { drop = DropWire(drop!), later = outcome == BranchLedger.DropOutcome.Later }, ct);
            await Service.FollowBranchesAsync(project.Key, project.Name, ct).ConfigureAwait(false);
            return;
        }
        var (text, why) = outcome switch
        {
            BranchLedger.DropOutcome.AtWork => ("An agent is at work on it", "at-work"),
            BranchLedger.DropOutcome.OwnFolder => ("It is checked out in the project's own folder; switch that to another branch first", "own-folder"),
            BranchLedger.DropOutcome.IsBase => ("Work of this project starts from it and ends on it (bctl backlog plans --project P --branch, or an item that names it)", "base-branch"),
            BranchLedger.DropOutcome.NotSaved => ("A copy of the work could not be kept, so nothing was dropped", "not-saved"),
            _ => ("The branch has moved on since you looked at it", "changed"),
        };
        await RefuseAsync(client, request, text, why, ct);
    }

    private async Task<(string Key, string Name)?> BranchProjectAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var (ok, key) = await OptionalProjectAsync(client, request, ct);
        if (!ok) return null;
        if (key is not null && Service.Branches is not null) return (key, _projects.Get(key)?.Name ?? key);
        await RefuseAsync(client, request, key is null ? "Name a project" : "This server does not follow branches", "bad-request", ct);
        return null;
    }

    /// <summary>The named branch as it is now, or refused: there is none with work that is not merged.</summary>
    private async Task<BranchWork?> SeenBranchAsync(ServerClient client, JsonRpcRequest request, (string Key, string Name) project, CancellationToken ct)
    {
        var name = Clean(request.GetStringParam("branch"), MaxKeyChars);
        var seen = await Service.Branches!.LookAsync(project.Key, ct).ConfigureAwait(false);
        if (seen.NotOnMain.FirstOrDefault(b => b.Facts.Name == name) is { } work) return work;
        await RefuseAsync(client, request, "No branch of that name has work that is not merged", "unknown-branch", ct);
        return null;
    }

    /// <summary>For the lists of projects; null: this server follows none.</summary>
    private object[]? BranchCountsWire() => Service.Branches is null ? null
        : [.. Service.BranchCounts.Select(c => (object)new { project = c.Project, name = c.Name, notOnMain = c.NotOnMain, leftovers = c.Leftovers })];

    private static object BranchWire(BranchWork b) => new
    {
        name = b.Facts.Name,
        tip = b.Facts.Tip,
        standing = b.Standing switch
        {
            BranchStanding.Leftover => "leftover",
            BranchStanding.Proposed => "proposed",
            BranchStanding.AtWork => "at-work",
            BranchStanding.Merged => "merged",
            _ => "untold",
        },
        commits = b.Facts.Commits,
        uncommitted = b.Facts.Uncommitted,
        target = b.Facts.Target,
        changedAt = Ms(b.Facts.ChangedAt),
        by = b.Agent ?? b.Facts.By,
        worktree = b.Facts.Worktree,
        local = b.Facts.Local,
        remote = b.Facts.Remote,
        request = b.Request is { } r ? new { number = r.Number, state = r.State, url = r.Url } : null,
        requestTold = b.RequestTold,
    };

    private static object DropWire(BranchDrop d) => new { branch = d.Branch, tip = d.Tip, reason = d.Reason, by = d.By, at = Ms(d.At), bundle = d.Bundle is not null, until = Ms(d.At + BranchDrops.Kept) };
}
