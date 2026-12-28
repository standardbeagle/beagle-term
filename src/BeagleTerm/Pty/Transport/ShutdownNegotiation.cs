using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The window's half of replacing a running session server: ask the daemon to warn what runs under it, then wait for
/// ITS go-ahead. The daemon owns the decision (<c>server.announceShutdown</c>: a reason, a deadline, when-idle); this
/// only passes the facts and reads the verdict — the user's Replace now / Replace when all idle / Cancel arrive at the
/// daemon as further announces and a cancel (<c>shutdown:announce</c>, <c>shutdown:cancel</c>), never here.
///
/// <para>
/// <b>When there is nothing to wait on, it says go.</b> A daemon that does not know the method (an older build — which
/// is the case this exists for, once there is one that does), a bridge that broke, a status that stops answering: the
/// replacement the user asked for goes ahead as it always did. Only a cancelled plan stops it.
/// </para>
/// <para>
/// <b>Except where the daemon asks.</b> One that says <c>askUnsaved</c> holds its plan while the user is asked about shells whose text
/// it could not save. There only its own word is a go-ahead: a broken bridge is none, since the question can be open unseen, and no time
/// that passes is, since the user may have chosen to wait for idle.
/// </para>
/// </summary>
internal static class ShutdownNegotiation
{
    /// <summary>How long past the daemon's own deadline the wait goes on, for a daemon that proceeds a moment late.</summary>
    internal static readonly TimeSpan Slack = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);

    /// <summary>True: go ahead and replace. False: the user cancelled the shutdown, so the old server stays.</summary>
    /// <param name="liveUpgrade">
    /// The replace will be tried live first (the deploy's <c>--upgrade-daemon</c>; <see cref="RemoteConnectionBase.LiveUpgradeEnabled"/>).
    /// Passed to the daemon as a fact: whether it CAN, and so what its plan waits for and tells each terminal, is its answer.
    /// </param>
    /// <param name="resumes">The caller's next connection takes up a plan that waits for idle (<see cref="ResumeUntilIdleAsync"/>).</param>
    public static Task<bool> WaitForGoAheadAsync(ISessionBridge bridge, string reason, TimeSpan? pollEvery,
        Action<string>? log, CancellationToken ct, TimeProvider? time = null, bool liveUpgrade = false, Action<string>? onPlan = null,
        bool resumes = false)
        => WaitForGoAheadAsync((method, args, token) => bridge.SendRequestAsync(method, args, token), reason, pollEvery, log, ct, time, liveUpgrade, onPlan, resumes);

    /// <summary>The same, over any way of asking the daemon a question (the seam the tests use).</summary>
    internal static async Task<bool> WaitForGoAheadAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send,
        string reason, TimeSpan? pollEvery, Action<string>? log, CancellationToken ct, TimeProvider? time = null,
        bool liveUpgrade = false, Action<string>? onPlan = null, bool resumes = false)
    {
        // A request that takes too long ends as cancelled as well: only the caller's own token means that nobody waits any more.
        time ??= TimeProvider.System;
        JsonRpcResponse announce;
        try
        {
            announce = await send("server.announceShutdown",
                new { action = "replace", reason, liveUpgrade, askUnsaved = true, resumes }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The server may have taken it all the same, and asks. One that answers nothing at all is replaced, as its user wants.
            try { announce = await send("server.shutdownStatus", null, ct).ConfigureAwait(false); }
            catch (Exception again) when (!ct.IsCancellationRequested)
            {
                if (ex is OperationCanceledException || again is OperationCanceledException)
                {
                    log?.Invoke("the session server took too long to answer the shutdown announcement; nothing replaced");
                    return false;
                }
                announce = new JsonRpcResponse(0, null, null);
            }
            if (announce.IsError || announce.Result is null)
            {
                log?.Invoke($"shutdown announce failed ({ex.GetType().Name}); replacing without a warning");
                return true;
            }
            if (!(announce.Result.Value.TryGetProperty("plan", out var taken) && taken.ValueKind == JsonValueKind.Object))
            {
                log?.Invoke($"shutdown announce failed ({ex.GetType().Name}) and the session server holds no plan; nothing replaced");
                return false;
            }
        }
        if (announce.IsError || announce.Result is not { } result)
        {
            log?.Invoke("the session server does not take a shutdown announcement (an older build); replacing without a warning");
            return true;
        }
        ReportPlan(result, onPlan);
        if (!IsPending(result, out var remaining)) return true;
        var mayAsk = result.TryGetProperty("plan", out var announced) && announced.ValueKind == JsonValueKind.Object && Flag(announced, "askUnsaved");
        async Task<bool> LostAsync(string how)
        {
            if (!mayAsk) return true;
            log?.Invoke($"lost the session server while it warned its terminals ({how}); nothing replaced");
            // Or it would go on asking about a replace that does not come. Over a broken bridge the server finds that out itself.
            try { await GiveUpAsync(send, Text(announced, "id"), "the window that asked for it lost the server", ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log?.Invoke($"ending the plan failed ({ex.GetType().Name})"); }
            return false;
        }

        var giveUp = time.GetUtcNow() + remaining + Slack;
        var every = pollEvery ?? PollEvery;
        while (mayAsk || time.GetUtcNow() < giveUp)
        {
            await Task.Delay(every, time, ct).ConfigureAwait(false);
            JsonRpcResponse status;
            try { status = await send("server.shutdownStatus", null, ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { return await LostAsync(ex.GetType().Name).ConfigureAwait(false); }
            if (status.IsError || status.Result is not { } s) return await LostAsync("no answer").ConfigureAwait(false);
            // No plan any more: it was cancelled (or never took). Anything else that is not pending is the go-ahead.
            // (The wire omits nulls, so "no plan" is a missing property as often as a null one.)
            var hasPlan = s.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object;
            if (!hasPlan && !(s.TryGetProperty("proceeding", out var p) && p.ValueKind == JsonValueKind.True))
            {
                log?.Invoke("the shutdown was cancelled; the session server stays");
                return false;
            }
            if (!IsPending(s, out _)) return true;
        }
        return true;
    }

    // ---- Replace when idle --------------------------------------------------------------------------------

    /// <summary>How often a when-idle wait asks. Slower than the grace poll: it can last hours.</summary>
    internal static readonly TimeSpan IdlePollEvery = TimeSpan.FromSeconds(2);

    /// <summary>How a when-idle wait ended.</summary>
    internal enum IdleWaitOutcome
    {
        /// <summary>The daemon gave the go-ahead (every terminal idle, or the user said now): replace.</summary>
        Replace,

        /// <summary>The plan was cancelled (the user kept the older server): do not replace, and say it is still older.</summary>
        Keep,

        /// <summary>
        /// The wait could not go on (the bridge broke, the daemon stopped answering). Unlike the grace wait this is
        /// NEVER a go-ahead — replacing on silence is how a working agent is cut short. The plan stays on the daemon,
        /// and the next connection to the host picks the wait up again (<see cref="ResumeUntilIdleAsync"/>).
        /// </summary>
        Abandoned,

        /// <summary>
        /// The plan is still pending and has waited as long as the caller asked to (<c>askAfter</c>): the daemon said so
        /// (<c>overdue</c>). The plan is left as it is; the caller decides — an upgrade deferred for working chats asks.
        /// </summary>
        Overdue,
    }

    /// <summary>
    /// "Replace when idle": asks the daemon for an until-idle replace plan (<c>untilIdle</c>: no deadline; it proceeds once
    /// no terminal is working or waiting for input) and waits for its verdict however long that takes.
    ///
    /// <para>
    /// A daemon that predates the plan query (<c>server.shutdownPreview</c> came with <c>untilIdle</c>) would read the
    /// announce as a plain 30-second replace and cut every agent short, so it is never announced to: the wait is then
    /// kept on this side over <c>process.listActivity</c> (<see cref="LegacyWaitAsync"/>), with the same rule.
    /// </para>
    /// </summary>
    /// <param name="onDrain">
    /// Told what the drain waits on, each time it is read (plan id, working, needs-input, whether this side keeps the wait
    /// for an older daemon): the Drain phase of the window's replace flow (<see cref="ReplaceFlows"/>).
    /// </param>
    /// <param name="onPlan">Told the id of a plan this announce STARTED, for <see cref="GiveUpAsync"/>; not of one it joined.</param>
    /// <param name="askUnsaved">The user asked for it: the daemon asks them before it ends a shell whose text it could not save.</param>
    internal static async Task<IdleWaitOutcome> WaitUntilIdleAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send,
        string reason, TimeSpan? pollEvery, Action<string>? log, CancellationToken ct, TimeProvider? time = null,
        Action<string?, int, int, bool>? onDrain = null, bool liveUpgrade = false, TimeSpan? askAfter = null, Action<string>? onPlan = null,
        bool askUnsaved = false)
    {
        time ??= TimeProvider.System;
        var every = pollEvery ?? IdlePollEvery;
        JsonRpcResponse preview;
        try { preview = await send("server.shutdownPreview", new { liveUpgrade }, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"asking what a replace would end failed ({ex.GetType().Name}); nothing replaced");
            return IdleWaitOutcome.Abandoned;
        }
        if (preview.IsError || preview.Result is null)
        {
            log?.Invoke("the session server cannot wait for idle itself (an older build); waiting on its terminals from here");
            return await LegacyWaitAsync(send, every, log, ct, time, onDrain).ConfigureAwait(false);
        }

        JsonRpcResponse announce;
        try
        {
            announce = askAfter is { } after
                ? await send("server.announceShutdown", new { action = "replace", reason, untilIdle = true, liveUpgrade,
                    askAfterSeconds = (int)Math.Ceiling(after.TotalSeconds) }, ct).ConfigureAwait(false)
                : await send("server.announceShutdown", new { action = "replace", reason, untilIdle = true, liveUpgrade, askUnsaved, resumes = askUnsaved }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"the when-idle announce failed ({ex.GetType().Name}); nothing replaced");
            return IdleWaitOutcome.Abandoned;
        }
        if (announce.IsError || announce.Result is not { } result)
        {
            log?.Invoke("the session server refused the when-idle replace; nothing replaced");
            return IdleWaitOutcome.Abandoned;
        }
        ReportPlan(result, onPlan);
        if (Flag(result, "proceeding")) return IdleWaitOutcome.Replace;
        if (!Flag(result, "pending")) return IdleWaitOutcome.Keep;
        ReportDrain(result, onDrain);
        return await PollPlanAsync(send, every, log, ct, time, onDrain, stopWhenOverdue: askAfter is not null).ConfigureAwait(false);
    }

    /// <summary>
    /// The replacement this side announced does not come after all: its plan ends, also one that proceeds, or the daemon would hold
    /// the chats' queues for it. Only that plan, by its id: another one is somebody else's.
    /// </summary>
    /// <param name="planId">
    /// Null when this window started none: an automatic upgrade's plan of the window before a restart, or of a lost connection, is
    /// found by its <see cref="AutomaticReason"/>. Nobody else would end it.
    /// </param>
    internal static async Task GiveUpAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send, string? planId, string reason, CancellationToken ct)
    {
        if (planId is null)
        {
            var status = await send("server.shutdownStatus", null, ct).ConfigureAwait(false);
            if (status.IsError || status.Result is not { ValueKind: JsonValueKind.Object } s
                || !s.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object
                || !Flag(plan, "liveUpgrade") || Text(plan, "requestedBy") != "window" || Text(plan, "reason") != AutomaticReason) return;
            planId = Text(plan, "id");
        }
        if (planId is not null) await send("server.cancelShutdown", new { id = planId, reason, notComing = true }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The user keeps the older server: the daemon's plan ends, whoever started it. One that proceeds already is ended only by the window
    /// that announced it, by its id (<see cref="GiveUpAsync"/>); it would hold the chats' queues for a replacement that does not come.
    /// </summary>
    /// <param name="ownPlan">The plan this window started there, if it did.</param>
    /// <param name="onlyAWindowsReplace">Leave a stop alone, and what this window or, when it started none, any window did not announce.</param>
    /// <param name="shownPlan">The plan the user was shown: another one that has taken its place stays. Null: whichever waits.</param>
    internal static async Task KeepServerAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send, string? ownPlan, bool onlyAWindowsReplace, CancellationToken ct,
        string? shownPlan = null)
    {
        const string reason = "kept the older server";
        var id = shownPlan;
        if (onlyAWindowsReplace)
        {
            var status = await send("server.shutdownStatus", null, ct).ConfigureAwait(false);
            if (status.IsError || status.Result is not { ValueKind: JsonValueKind.Object } s
                || !s.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object || Text(plan, "action") != "replace") return;
            id = Text(plan, "id");
            if (ownPlan is not null ? id != ownPlan : Text(plan, "requestedBy") != "window") return;
        }
        await send("server.cancelShutdown", new { id, reason }, ct).ConfigureAwait(false);
        if (ownPlan is not null) await GiveUpAsync(send, ownPlan, reason, ct).ConfigureAwait(false);
    }

    /// <summary>What an automatic upgrade says it waits for, on every host. A plan keeps the reason it was started with.</summary>
    internal const string AutomaticReason = "upgrading to a newer build when its agent chats finish their turns";

    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void ReportPlan(JsonElement announced, Action<string>? onPlan)
    {
        if (onPlan is null || Flag(announced, "alreadyPending")) return;
        if (announced.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) onPlan(id.GetString()!);
    }

    /// <summary>The plan's id and what it waits on, off an announce or a status reply (the plan, or its top level).</summary>
    private static void ReportDrain(JsonElement reply, Action<string?, int, int, bool>? onDrain)
    {
        if (onDrain is null) return;
        var plan = reply.TryGetProperty("plan", out var p) && p.ValueKind == JsonValueKind.Object ? p : reply;
        var id = plan.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
        onDrain(id, Int(plan, "working"), Int(plan, "needsInput"), false);
    }

    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

    /// <summary>
    /// Picks up a when-idle wait the daemon still holds — after this GUI restarted, or after the bridge it was waiting on
    /// broke. Null when there is nothing to resume (no plan, or not an until-idle replace): never starts one. An automatic upgrade's
    /// plan is not the user's "when idle", and only that upgrade's own check goes on with it: it asks first what would be cut off. Where this is asked, no such check runs, so the
    /// plan is ended: it would hold the chats' queues with nobody following it.
    /// </summary>
    internal static async Task<IdleWaitOutcome?> ResumeUntilIdleAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send,
        TimeSpan? pollEvery, Action<string>? log, CancellationToken ct, TimeProvider? time = null,
        Action<string?, int, int, bool>? onDrain = null)
    {
        JsonRpcResponse status;
        try { status = await send("server.shutdownStatus", null, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        if (status.IsError || status.Result is not { } s) return null;
        if (!(s.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object)) return null;
        if (!Flag(plan, "untilIdle") || !(plan.TryGetProperty("action", out var a) && a.GetString() == "replace")) return null;
        if (Text(plan, "reason") == AutomaticReason)
        {
            try { await GiveUpAsync(send, null, "the upgrade does not come now", ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log?.Invoke($"ending the automatic upgrade's plan failed ({ex.GetType().Name})"); }
            return null;
        }
        if (Flag(s, "proceeding")) return IdleWaitOutcome.Replace;
        if (!Flag(s, "pending")) return null;
        log?.Invoke("resuming the wait for every terminal to be idle before replacing the session server");
        ReportDrain(s, onDrain);
        return await PollPlanAsync(send, pollEvery ?? IdlePollEvery, log, ct, time ?? TimeProvider.System, onDrain).ConfigureAwait(false);
    }

    private static async Task<IdleWaitOutcome> PollPlanAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send,
        TimeSpan every, Action<string>? log, CancellationToken ct, TimeProvider time, Action<string?, int, int, bool>? onDrain = null,
        bool stopWhenOverdue = false)
    {
        while (true)
        {
            await Task.Delay(every, time, ct).ConfigureAwait(false);
            JsonRpcResponse status;
            try { status = await send("server.shutdownStatus", null, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke($"lost the session server while waiting for idle ({ex.GetType().Name}); the wait resumes on the next connection");
                return IdleWaitOutcome.Abandoned;
            }
            if (status.IsError || status.Result is not { } s)
            {
                log?.Invoke("the session server stopped answering while waiting for idle; nothing replaced");
                return IdleWaitOutcome.Abandoned;
            }
            if (Flag(s, "proceeding")) return IdleWaitOutcome.Replace;
            var hasPlan = s.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object;
            if (!hasPlan)
            {
                log?.Invoke("the when-idle replace was cancelled; the session server stays");
                return IdleWaitOutcome.Keep;
            }
            // A plan that is pending is waited on. One that is someone else's (the user switched it to a stop) is theirs.
            if (!Flag(s, "pending")) return IdleWaitOutcome.Replace;
            ReportDrain(s, onDrain);
            if (stopWhenOverdue && Flag(plan, "overdue")) return IdleWaitOutcome.Overdue;
        }
    }

    /// <summary>
    /// The when-idle wait for a daemon too old to hold it: the same rule — no terminal working or waiting for input — read
    /// from <c>process.listActivity</c> on every poll. There is no plan to cancel; the caller's token ends the wait.
    /// </summary>
    private static async Task<IdleWaitOutcome> LegacyWaitAsync(Func<string, object?, CancellationToken, Task<JsonRpcResponse>> send,
        TimeSpan every, Action<string>? log, CancellationToken ct, TimeProvider time, Action<string?, int, int, bool>? onDrain = null)
    {
        while (true)
        {
            JsonRpcResponse list;
            try { list = await send("process.listActivity", null, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke($"lost the session server while waiting for idle ({ex.GetType().Name}); nothing replaced");
                return IdleWaitOutcome.Abandoned;
            }
            if (list.IsError || list.Result is not { } r)
            {
                log?.Invoke("the session server cannot list its terminals; nothing replaced");
                return IdleWaitOutcome.Abandoned;
            }
            var legacy = LegacyPreview.FromActivity(r);
            if (!legacy.Busy) return IdleWaitOutcome.Replace;
            // No daemon plan to name: this side holds new work for it (ReplaceFlows.LegacyDrainPlan).
            onDrain?.Invoke(null, legacy.Working, legacy.NeedsInput, true);
            await Task.Delay(every, time, ct).ConfigureAwait(false);
        }
    }

    private static bool Flag(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool IsPending(JsonElement result, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (!(result.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.True)) return false;
        if (result.TryGetProperty("remainingMs", out var ms) && ms.TryGetInt64(out var value))
            remaining = TimeSpan.FromMilliseconds(Math.Max(0, value));
        else if (result.TryGetProperty("plan", out var plan) && plan.TryGetProperty("remainingMs", out var pms) && pms.TryGetInt64(out var pv))
            remaining = TimeSpan.FromMilliseconds(Math.Max(0, pv));
        return true;
    }
}

/// <summary>
/// <c>server.shutdownPreview</c>'s answer for a daemon that predates it, built from its <c>process.listActivity</c>: the
/// same counts and the same row shape, so the window renders one thing. Compatibility only — a current daemon answers the
/// preview itself, and this rule (working and needs-input are busy; a read-only feed is not a terminal) mirrors
/// <c>ShutdownPlanner.Preview</c>.
/// </summary>
internal sealed record LegacyPreview(int Total, int Working, int NeedsInput, int Idle, IReadOnlyList<(string ProcessId, string Name, string State)> Rows)
{
    public bool Busy => Working + NeedsInput > 0;

    public static LegacyPreview FromActivity(JsonElement listActivityResult)
    {
        var rows = new List<(string, string, string)>();
        if (listActivityResult.TryGetProperty("processes", out var ps) && ps.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in ps.EnumerateArray())
            {
                if (p.TryGetProperty("readonly", out var ro) && ro.ValueKind == JsonValueKind.True) continue;
                var id = p.TryGetProperty("processId", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()! : null;
                if (id is null) continue;
                var name = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : id;
                var state = p.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString()! : "unknown";
                rows.Add((id, name, state));
            }
        }
        return new LegacyPreview(rows.Count, rows.Count(r => r.Item3 == "working"), rows.Count(r => r.Item3 == "needs-input"),
            rows.Count(r => r.Item3 == "idle"), rows);
    }

    /// <summary>The preview's wire shape (<c>ShutdownPreview.Wire</c>), marked <c>legacy</c>.</summary>
    public object Wire() => new
    {
        total = Total,
        working = Working,
        needsInput = NeedsInput,
        idle = Idle,
        other = Total - Working - NeedsInput - Idle,
        quiet = !Busy,
        legacy = true,
        terminals = Rows
            .OrderByDescending(r => r.State == "working").ThenByDescending(r => r.State == "needs-input").ThenBy(r => r.Name, StringComparer.Ordinal)
            .Take(64)
            .Select(r => new { processId = r.ProcessId, name = r.Name, state = r.State })
            .ToArray(),
    };
}
