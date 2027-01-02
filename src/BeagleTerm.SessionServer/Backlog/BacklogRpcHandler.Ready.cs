using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What clients see and change of Entered and Ready to run (docs/design/backlog/READY.md). The rule itself is the service's.</summary>
internal sealed partial class BacklogRpcHandler
{
    private const string NoPlannerText = "This host has no agent that can write plans. Write it yourself: bctl backlog set-plan";
    internal const int MaxSharedFiles = 100, MaxMergeChars = 500, MaxWirePaths = 100;

    /// <summary>Null on a backlog that starts items without a plan: clients then show it as before.</summary>
    private object? ReadyWire(BacklogItem i)
    {
        if (!Service.PlansFirst) return null;
        var why = Service.NotReadyBecause(i);
        var planning = Service.IsPlanning(i.Id);
        var changed = Service.ChangedSince(i);
        var common = why is { Why: NotReady.Overlaps, ItemId: { } other } ? Service.CommonFiles(i, other) : null;
        return new
        {
            revision = i.PlanRevision,
            now = planning,
            since = planning && i.PlanLooks is [.., var began] ? Ms(began) : (long?)null,
            asked = i.PlanAskedAt is not null,
            answered = i.PlanAnswered,
            // The same, for a client from before 2027.
            waits = i.PlanAnswered,
            // Its question waits for the user, in the post that names the item.
            asks = Service.AsksUser(i),
            problem = i.PlanProblem,
            // Part of `why` too; on its own for a client that shows something else of the item, such as its question.
            waitsBehind = WaitsBehindText(Service.PutBackWaitOf(i)),
            startAsked = i.StartAskedAt is not null,
            why = why is { Why: { } code } ? new { code, itemId = why.ItemId, about = why.About, text = NotReadyText(why, i),
                // Which files both change, and whether the plan or the branch of each brings them.
                files = common?.Take(MaxWirePaths).Select(f => new { path = f.Path, by = f.By, otherBy = f.OtherBy }).ToArray(), filesTotal = common?.Count } : null,
            plan = i.Plan is { } p ? new
            {
                summary = p.Summary,
                touches = p.Touches.Take(MaxWirePaths).ToArray(),
                touchesTotal = p.Touches.Count,
                changesNothing = p.ChangesNothing,
                reliesOn = p.ReliesOn.Take(MaxWirePaths).ToArray(),
                reliesOnTotal = p.ReliesOn.Count,
                changedSince = changed.Take(MaxWirePaths).ToArray(),
                changedSinceTotal = changed.Count,
                commit = p.CheckedCommit == BacklogMain.NoGit ? null : p.CheckedCommit,
                // Of the branch the commit was read from; null: the repository's default.
                baseBranch = p.BaseBranch,
                checkedAt = Ms(p.CheckedAt),
                testedBy = p.TestedBy,
                needs = p.Needs is { } n ? new { cores = n.Cores, memMb = n.MemMb, kind = n.Kind } : null,
                size = p.Size,
                refactorFirst = p.RefactorFirst is { } r ? new { what = r.What, serves = r.Serves } : null,
                dependsOn = p.DependsOn,
                questions = p.Questions,
                choices = p.Choices?.Select(c => new { question = c.Question, options = c.Options.Select(o => new { label = o.Label, detail = o.Detail }).ToArray(), recommended = c.Recommended, why = c.Why }).ToArray(),
                writtenBy = p.WrittenBy,
                writtenAt = Ms(p.WrittenAt),
            } : null,
            answers = i.PlanAnswers?.Select(a => new { question = a.Question, answer = a.Answer }).ToArray(),
            // What a started item let go of since its start, and when.
            released = i.ReleasedFiles?.Take(MaxWirePaths).Select(r => new { path = r.Path, at = Ms(r.At) }).ToArray(),
            releasedTotal = i.ReleasedFiles?.Count,
            used = i.PlanUse is { } u ? UseWire(u) : null,
            landing = i.Landing,
            changesNoFile = i.ChangesNoFile,
            maySettle = Service.MaySettle(i),
            // Its agent said so within its turn; carried out when that is over.
            saidDone = i is { State: BacklogStates.Running, Landing: null, LandingSaid: not null },
        };
    }

    /// <summary>Why an item that waits has not started, in the words its row shows; null when nothing holds it.</summary>
    /// <param name="sight">One look at the whole backlog, for whoever asks of many items at once.</param>
    internal string? WhyWaits(BacklogItem i, BacklogService.ReadySight? sight = null)
    {
        if (!Service.PlansFirst || (sight is null ? Service.NotReadyBecause(i) : Service.NotReadyBecause(i, sight)) is not { Why: not null } why) return Service.WaitOf(i).Text;
        return NotReadyText(why, i, sight?.PutBackOf(i.Id)) + (Service.CpuWaitOfPlan(i, why) is { } cpu ? $"; {cpu}" : "");
    }

    /// <summary>Why "Start now" does nothing for it, and so what would help.</summary>
    private string NotReadyText(BacklogItem? item) =>
        item is null || Service.NotReadyBecause(item) is not { Why: not null } why ? "That item is not ready to run yet" : $"That item is not ready to run yet: {NotReadyText(why, item)}{HowToRelease(why)}";

    /// <summary>What the agent in the way could do about it. Not in the row every window shows: it is for whoever asked for the start.</summary>
    private string HowToRelease(ReadyVerdict why) => why is { Why: NotReady.Overlaps, ItemId: { } other } && Service.Store.Get(other) is { MayReleaseFiles: true }
        ? $". Its agent can let go of files it will not change: {ReleaseCommand(other)}" : "";

    private static string ReleaseCommand(string id) => $"bctl backlog release-files {id} PATH…";

    private string NotReadyText(ReadyVerdict why, BacklogItem i, BacklogService.PutBackWait? putBack = null)
    {
        var text = why.Why == NotReady.Held ? BacklogService.HeldText(i) : WhyText(why, i);
        return WaitsBehindText(putBack ?? Service.PutBackWaitOf(i)) is { } behind ? $"{text}. {behind}" : text;
    }

    /// <summary>How many wait behind a put-back item, and which put-back one it waits behind itself; null when neither. Whatever else is said of the item, this is said too.</summary>
    private string? WaitsBehindText(BacklogService.PutBackWait wait)
    {
        var count = wait.Behind switch { 0 => null, 1 => "1 item waits behind it", var n => $"{n} items wait behind it" };
        if (wait.Before is not [var nearest, .. var others]) return count;
        var more = others.Count switch { 0 => "", 1 => " and 1 other item", var n => $" and {n} other items" };
        return (count is null ? "" : count + ". ") + $"You put back “{Service.Store.Get(nearest)?.Title ?? "another item"}”{more}, which it waits behind, so its turn may never come";
    }

    private static object UseWire(PlanUse u) => new
    {
        tries = u.Tries, seconds = Math.Round(u.Seconds), inputTokens = u.InputTokens, cachedTokens = u.CachedTokens, outputTokens = u.OutputTokens, listCostUsd = u.ListCostUsd,
    };

    /// <summary>One sentence every client shows as it is.</summary>
    private string WhyText(ReadyVerdict why, BacklogItem item)
    {
        var other = why.ItemId is { } id ? Service.Store.Get(id)?.Title is { } title ? $"“{title}”" : "another item" : "";
        // Nothing here says that its work is done; the user may know.
        var rests = why.ItemId is { } holder && Service.Store.Get(holder) is { State: BacklogStates.Running, IsFreed: false } open
            && Service.SlotOf(open) is { Finished: true } or { Kind: BacklogSlotKind.Unsure }
            ? ". Its agent has stopped, and its work is not seen on main; if it is done, say so on that item" : "";
        return why.Why switch
        {
            NotReady.NoHost => BacklogService.NoHostText,
            NotReady.NoPlan => "No plan yet",
            NotReady.PlannedAgain => "Its plan is written again",
            NotReady.Question => item.PlanAnswered ? "You answered; it waits for a new plan" : Service.AsksUser(item) ? "The plan has a question for you" : "Its plan is written again",
            NotReady.CodeChanged => $"The code it was planned for changed: {why.About}",
            NotReady.WaitsFor when item.Plan is null => $"It is planned once the work of {other} is on main{rests}",
            NotReady.WaitsFor => $"Waits until the work of {other} is on main{rests}",
            NotReady.NeedsMissing => Service.Store.Get(why.ItemId!) is null ? "It needs an item that is no longer in the backlog" : $"It needs the work of {other}, which was given up",
            NotReady.UnplannedWork => $"{other} works in this project without a plan, so it may change the same files{rests}",
            NotReady.Overlaps => why.CommonFiles > 0 ? $"{other} changes {why.CommonFiles} of the same files{rests}" : $"{other} may change any file of this project{rests}",
            _ => "Not ready",
        };
    }

    /// <param name="proposed">Documents that could be shared too; null where nobody looked, or main's history can't be read.</param>
    private object? PlansWire(string? project, IReadOnlyList<SharedFileProposal>? proposed = null)
    {
        if (!Service.PlansFirst) return null;
        var used = Service.List().Where(i => i.PlanUse is not null).Select(i => i.PlanUse!).ToList();
        return new
        {
            onItsOwn = Service.PlanSettings.OnItsOwn,
            writer = Service.PlanWriter is not null,
            accountShort = Service.AccountShort,
            // `backlog.add` takes `planNow` and `notifyOnPlan`; a host from before them would leave both out without a word.
            tellsWhenPlanned = PlanNotices is not null,
            // Of the items still listed: enough to see what a plan costs here.
            used = used.Count == 0 ? null : UseWire(used.Aggregate((a, b) => a + b)),
            usedItems = used.Count,
            shared = project is null ? null : Service.SharedIn(project).All.Select(f => new { path = f.Path, merge = f.Merge }).ToArray(),
            proposedShared = proposed?.Select(p => new { path = p.File.Path, merge = p.File.Merge, changes = p.Changes, days = (int)SharedFileProposals.Within.TotalDays }).ToArray(),
        };
    }

    private async Task HandleSetPlan(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        if (GetIntParam(request, "revision") is not { } revision || request.GetParam("plan") is not { ValueKind: JsonValueKind.Object } told)
        {
            await RefuseAsync(client, request, "Give the plan, and the revision it replaces (0 for the first)", "bad-request", ct);
            return;
        }
        var commit = told.TryGetProperty("commit", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
        var (plan, _) = ClaudePlanWriter.Read(told.GetRawText(), commit, DateTime.UtcNow, WorkPlan.Client);
        client.TryDeclareWindow(request);
        if (plan is null) await RefuseAsync(client, request, "That is not a plan", "bad-request", ct);
        // Another plan would take the question away before the user has seen it. Once answered, an agent may go on where the
        // host has no planner of its own, or that one failed; else the answer went to it. What the planner asked, whoever added the item may know.
        else if (!client.IsWindow && Service.Store.Get(id) is { Plan.Questions.Count: > 0 } asks && (!asks.PlanAnswered || Service.WritesNextPlan(asks))
            && !asks.MayReplaceQuestion(CallerIdentity.Of(client, request)))
            await RefuseAsync(client, request, asks.PlanAnswered ? "The user has answered, and this host writes the next plan itself"
                : "Its plan has a question for the user, who answers it in the window", "question", ct);
        else
        {
            var answer = Service.SetPlan(id, Service.Store.Get(id) is { } its ? plan with { BaseBranch = Service.BaseBranchOf(its) } : plan, revision);
            if (answer is { Outcome: BacklogService.Outcome.NotQueued, Item.MayReleaseFiles: true })
                await RefuseAsync(client, request, $"That item has started, so its plan stays as it is. Its agent can let go of files it will not change: {ReleaseCommand(id)}", "not-queued", ct);
            else await AnswerAsync(client, request, () => answer, ct);
        }
    }

    private async Task HandleReleaseFiles(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        client.TryDeclareWindow(request);
        var paths = request.GetParam("paths") is { ValueKind: JsonValueKind.Array } told && told.GetArrayLength() is > 0 and <= MaxWirePaths
            ? told.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.String ? Clean(p.GetString(), MaxPathChars) : null).ToList() : [null];
        if (paths.Contains(null))
        {
            await RefuseAsync(client, request, $"Name 1 to {MaxWirePaths} files of its plan, each by its path in the repository", "bad-request", ct);
            return;
        }
        var (outcome, item, why) = await Service.ReleaseFilesAsync(id, [.. paths.OfType<string>()], CallerIdentity.Of(client, request).ProcessId, client.IsWindow, ct).ConfigureAwait(false);
        if (outcome == BacklogService.Outcome.Refused) await RefuseAsync(client, request, why!, "not-released", ct);
        else await AnswerAsync(client, request, () => (outcome, item, null), ct);
    }

    private async Task HandlePlanNow(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        client.TryDeclareWindow(request);
        if (!Service.PlansFirst || Service.PlanWriter is null) await RefuseAsync(client, request, NoPlannerText, "no-planner", ct);
        else await AnswerAsync(client, request, () => With(Service.AskForPlan(id, client.IsWindow)), ct);
    }

    private async Task HandleStart(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        client.TryDeclareWindow(request);
        if (GetIntParam(request, "revision") is not { } revision) await RefuseAsync(client, request, "Give the revision of the plan you saw", "bad-request", ct);
        else await AnswerAsync(client, request, () => With(Service.StartNext(id, revision, client.IsWindow)), ct);
    }

    private async Task HandleHold(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        client.TryDeclareWindow(request);
        var move = Clean(request.GetStringParam("move"), MaxIdChars);
        // Without plans nothing is held back but for a move to another host, and one that was may still go on.
        if (request.GetParam("held") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } held || (!Service.PlansFirst && move is null && held.GetBoolean()))
        {
            await RefuseAsync(client, request, "Say whether the item is held back (held: true) or may go on (false)", "bad-request", ct);
            return;
        }
        var (outcome, item) = move is null ? Service.SetHeld(id, held.GetBoolean(), client.IsWindow)
            : held.GetBoolean() ? Service.HoldForMove(id, move, request.GetParam("ifUnassigned") is { ValueKind: JsonValueKind.True },
                request.GetParam("files") is { ValueKind: JsonValueKind.True }, request.GetParam("baseBranch") is { ValueKind: JsonValueKind.True }) : Service.EndMove(id, move);
        if (outcome == BacklogService.Outcome.Changed) await RefuseAsync(client, request, "Somebody chose a host for it or holds it back", "changed", ct);
        else if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct);
        // For a move: how it was held before, and the branch its work starts from here. With none said here, it goes by what the other host says of the project.
        else if (item!.Move is { } before) await client.ReplyAsync(request, new { item = Wire(item), wasHeld = before.HeldAt is not null, heldByUser = before.HeldByUser, baseBranch = Service.BaseBranchOf(item) }, ct);
        else await client.ReplyAsync(request, new { item = Wire(item) }, ct);
    }

    private async Task HandleFinish(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        if (request.GetParam("landed") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } landed)
        {
            await RefuseAsync(client, request, "Say whether its work is on main (landed: true) or was given up (false)", "bad-request", ct);
            return;
        }
        var outcome = Service.SetLanding(id, landed.GetBoolean() ? BacklogLanding.Landed : BacklogLanding.GivenUp, CallerIdentity.Of(client, request).ProcessId);
        if (outcome == BacklogService.Outcome.NotQueued) await RefuseAsync(client, request, NothingToFinish(Service.Store.Get(id), landed.GetBoolean()), "not-waiting", ct);
        else await AnswerAsync(client, request, () => (outcome, Service.Store.Get(id), null), ct);
    }

    private string NothingToFinish(BacklogItem? item, bool landed) => item switch
    {
        { State: BacklogStates.Starting } => "It is just starting, so it needs its files. Say it again once it runs",
        { IsWaiting: false, Lease.State: BacklogLease.Completed } when !landed => "Its task is closed in its tracker already. Reopen the task there, and say why",
        { IsWaiting: false } when !landed => "Its tracker is being told that it is done. Reopen the task there, and say why",
        { Landing: BacklogLanding.Landed } => "Its work already counts as on main",
        { Landing: BacklogLanding.GivenUp } => "Its work was given up already",
        { State: BacklogStates.Running } when Service.PlansFirst => "Its agent is at work or stands at a prompt within its turn, or something it started still runs, so it needs its files. Say so once its turn is over, or let that agent say it itself: then it counts from the end of the turn. That it was not solved can be said at any time",
        { IsWaiting: true } => "It has not started, so there is no work to finish. If nobody is to do it, remove it",
        _ => "That item holds no files",
    };

    private async Task HandlePlanSettings(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var (ok, project) = await OptionalProjectAsync(client, request, ct);
        if (!ok) return;
        bool? onItsOwn = request.GetParam("onItsOwn") is { ValueKind: JsonValueKind.True or JsonValueKind.False } on ? on.GetBoolean() : null;
        List<SharedPath>? shared = null;
        if (request.GetParam("shared") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } told)
        {
            var files = Pairs(told, "path", "merge", MaxSharedFiles, MaxMergeChars);
            // Everything shared would switch the rule off.
            shared = files?.Select(f => new SharedPath(WorkArea.Normalize(f.First) ?? "", f.Second)).ToList();
            if (project is null || shared is null || shared.Any(f => f.Path.Length == 0))
            {
                await RefuseAsync(client, request, $"Give a project, and at most {MaxSharedFiles} shared files, each with a path in the repository and how it is merged", "bad-request", ct);
                return;
            }
        }
        var (readable, baseBranch) = await BaseBranchAsync(client, request, ct);
        if (!readable) return;
        if (baseBranch is not null && project is null)
        {
            await RefuseAsync(client, request, "Name the project whose work starts from that branch", "bad-request", ct);
            return;
        }
        var changes = onItsOwn is not null || shared is not null || baseBranch is not null;
        if (changes)
        {
            var outcome = Service.SetPlanSettings(onItsOwn, project, shared, baseBranch);
            if (outcome != BacklogService.Outcome.Done)
            {
                await RefuseOutcomeAsync(client, request, outcome, ct);
                return;
            }
        }
        // Reads git, so a change is answered without it.
        var proposed = project is null || changes || !Service.PlansFirst ? null : await Service.ProposeSharedAsync(project, ct);
        await client.ReplyAsync(request, new { plans = PlansWire(project, proposed), baseBranch = project is null ? null : Service.PlanSettings.BranchOf(project) }, ct);
    }

    private static (BacklogService.Outcome, BacklogItem?, string?) With((BacklogService.Outcome Outcome, BacklogItem? Item) answer) => (answer.Outcome, answer.Item, null);

    private async Task AnswerAsync(ServerClient client, JsonRpcRequest request, Func<(BacklogService.Outcome Outcome, BacklogItem? Item, string? Problem)> act, CancellationToken ct)
    {
        var (outcome, item, problem) = act();
        if (outcome == BacklogService.Outcome.Refused) await RefuseAsync(client, request, $"The plan can't be used: {problem}", "bad-plan", ct);
        else if (outcome == BacklogService.Outcome.Changed) await RefuseAsync(client, request, "The plan has changed since; look at it again", "changed", ct);
        else if (outcome != BacklogService.Outcome.Done) await RefuseOutcomeAsync(client, request, outcome, ct, item);
        else await client.ReplyAsync(request, new { item = Wire(item!) }, ct);
    }

    /// <summary>A list of two texts each; null when it is anything else, or too much.</summary>
    private static List<(string First, string Second)>? Pairs(JsonElement? told, string first, string second, int most, int longest)
    {
        if (told is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() > most) return null;
        var pairs = new List<(string, string)>();
        foreach (var e in list.EnumerateArray())
        {
            if (Text(e, first) is not { } a || Text(e, second) is not { } b) return null;
            pairs.Add((a, b));
        }
        return pairs;
        string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Clean(v.GetString(), longest) : null;
    }
}
