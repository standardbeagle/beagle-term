using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>How one live-only upgrade attempt ended.</summary>
internal enum LiveUpgradeAttemptOutcome
{
    /// <summary>The daemon handed everything to the new build; nothing was cut off.</summary>
    Upgraded,

    /// <summary>The daemon refused the handover at swap time and is still serving, on the old build. Ask before restarting it.</summary>
    Refused,

    /// <summary>The upgrade failed for another reason (staging, the host); its own error path has said so.</summary>
    Failed,
}

/// <summary>An attempt's outcome, with a fixed user-facing phrase for a refusal or failure (never host output).</summary>
internal readonly record struct LiveUpgradeAttempt(LiveUpgradeAttemptOutcome Outcome, string? Why = null);

/// <summary>
/// What a transport's manager gives <see cref="AutoLiveUpgrade"/> to act on one key: the daemon's preview, the live-only
/// upgrade, the user's replace, "later", and where the status goes. The remote managers and the local one each fill it;
/// the sequence and the rule are written once, here.
/// </summary>
internal sealed record AutoLiveUpgradeSteps(
    string Key,
    string? HostLabel,
    string? FromVersion,
    string? ToVersion,
    Func<bool, CancellationToken, Task<JsonElement?>> Preview,
    Func<CancellationToken, Task<LiveUpgradeAttempt>> UpgradeLiveOnly,
    Func<ServerReplaceMode, bool, bool> Replace,
    Action Later,
    IServerReplacementConfirmer Confirmer,
    Action<LiveUpgradePhase, string?> Status,
    Action<string> Log,
    bool AlwaysAsk = false)
{
    /// <summary>
    /// Waits for the host's working chats: starts the daemon's until-idle LIVE replace plan that asks back after the given
    /// time (<c>askAfterSeconds</c>) and returns how it ended, WITHOUT replacing anything (the caller does). Registered by
    /// the manager so the user's "Upgrade now" (<c>connection:replaceServer</c>) reaches it. Null: the transport cannot
    /// wait, and an upgrade that would wait asks instead.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task<ShutdownNegotiation.IdleWaitOutcome>>? WaitForChats { get; init; }

    /// <summary>
    /// Ends the plan this upgrade started, if it did, pending or proceeding (<see cref="ShutdownNegotiation.GiveUpAsync"/>); never another's.
    /// Best effort.
    /// </summary>
    public Func<CancellationToken, Task>? CancelPlan { get; init; }

    /// <summary>
    /// Whether the key is still connected to an older server. False ends a wait for a save: the next connection's own check goes on.
    /// </summary>
    public Func<bool> StillOlder { get; init; } = static () => true;

    /// <summary>Whether the user has chosen to keep the older server since this began: nothing is asked then, it is offered.</summary>
    public Func<bool> Kept { get; init; } = static () => false;

    /// <summary>The wait between two looks at a server that could not save. A test makes it immediate.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
}

/// <summary>
/// "When you can live upgrade a server without impacting agents or tasks, just do it with a status indicator on the UI and
/// no messages." The sequence, once, for every transport:
///
/// <list type="number">
///   <item>Ask the daemon what a LIVE upgrade would cut off (<c>server.shutdownPreview {liveUpgrade: true}</c>).</item>
///   <item>Nothing (<see cref="UpgradeImpact.NoImpact"/> — the daemon's own verdict, <see cref="LiveUpgradePolicy"/>):
///     upgrade live-only, with a status and nothing else. Refused at swap time: the old server keeps serving and the user
///     is asked whether to restart it, naming what a restart stops. Never a silent stop-and-restart.</item>
///   <item>Something: ask, naming exactly what would be cut off (<see cref="ServerReplacementQuestion.UpgradeImpact"/>),
///     Upgrade now or Later, recommending Later when it is busy. Upgrade now is the existing warned replace, live-only when
///     the preview was live (the user was told everything else keeps running). Later keeps the server, offered on the tab.</item>
///   <item>The daemon could not save something (<see cref="UpgradeImpact.NotSaved"/>): never a question, since a restart would lose
///     it. The status says what, and once it is saved all of this starts over, however long that takes.</item>
/// </list>
/// </summary>
internal static class AutoLiveUpgrade
{
    /// <summary>How long the daemon is given to say what an upgrade would cut off.</summary>
    internal static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How often a server that could not save is looked at.</summary>
    internal static readonly TimeSpan SavePoll = TimeSpan.FromMinutes(1);

    public static async Task RunAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        while (await RunOnceAsync(s, ct).ConfigureAwait(false) && await WaitForSaveAsync(s, ct).ConfigureAwait(false)) { }
    }

    /// <summary>
    /// An upgrade the user agreed to was refused: when that was over a save, it is tried again by itself as any other; else the older
    /// server is offered as it was.
    /// </summary>
    public static async Task RetryAfterRefusalAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        if ((await PreviewLiveAsync(s, ct).ConfigureAwait(false))?.NotSaved is not null)
        {
            await RunAsync(s, ct).ConfigureAwait(false);
            return;
        }
        await TakeBackAsync(s, ct).ConfigureAwait(false);
        s.Later();
    }

    private static async Task<UpgradeImpact?> PreviewLiveAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PreviewTimeout);
        try { return await ReadImpactAsync(s, live: true, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>Says what is not saved until it is. False when there is no older server to upgrade here any more.</summary>
    private static async Task<bool> WaitForSaveAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        // A plan still in force would hold the chats' queues meanwhile.
        await TakeBackAsync(s, ct).ConfigureAwait(false);
        var why = "something could not be saved";
        var said = false;
        while (true)
        {
            if (!s.StillOlder())
            {
                s.Status(LiveUpgradePhase.Failed, null);
                return false;
            }
            // One that does not answer is still the old one: the wait goes on, visibly.
            if (await PreviewLiveAsync(s, ct).ConfigureAwait(false) is { } now)
            {
                if (now.NotSaved is null)
                {
                    s.Log($"{s.Key}: everything is saved — trying the upgrade again");
                    return true;
                }
                why = now.NotSaved;
            }
            if (!said) s.Log($"{s.Key}: the upgrade waits, {why}");
            said = true;
            s.Status(LiveUpgradePhase.WaitingForSave, why);
            await s.Delay(SavePoll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One try. True when it cannot go on until the server has saved something.</summary>
    private static async Task<bool> RunOnceAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        var impact = await PreviewLiveAsync(s, ct).ConfigureAwait(false);
        if (impact?.NotSaved is not null) return true;

        // BEAGLE_UPGRADE_ASK=always: even an upgrade that cuts nothing off is a question.
        if (impact is { NoImpact: true } && !s.AlwaysAsk)
        {
            s.Log($"{s.Key}: nothing would be cut off — upgrading the session server live, without asking");
            return await UpgradeAsync(s, ct).ConfigureAwait(false);
        }

        // Only chats in the middle of a turn stand in the way: wait for their turns to end instead of asking.
        if (impact is { Defer: true } && !s.AlwaysAsk && s.WaitForChats is { } wait)
        {
            return await DeferAsync(s, impact, wait, ct).ConfigureAwait(false);
        }

        // A plan of this window before a restart would hold the chats' queues while the question waits, and after a "Later".
        await TakeBackAsync(s, ct).ConfigureAwait(false);
        await AskAsync(s, impact, impact is { Live: false, LiveUnavailable: { } why } ? $"it cannot be upgraded live: {why}" : null,
            liveOnly: impact?.Live == true, ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// The live-only upgrade with its status, and a question if the daemon refuses it at swap time. True when it refused over
    /// something it could not save.
    /// </summary>
    private static async Task<bool> UpgradeAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        s.Status(LiveUpgradePhase.Upgrading, null);
        LiveUpgradeAttempt attempt;
        try { attempt = await s.UpgradeLiveOnly(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            s.Log($"{s.Key}: the live upgrade did not complete ({ex.GetType().Name}: {ex.Message})");
            attempt = new(LiveUpgradeAttemptOutcome.Failed, "the host could not be reconnected after the upgrade");
        }
        switch (attempt.Outcome)
        {
            case LiveUpgradeAttemptOutcome.Upgraded:
                s.Status(LiveUpgradePhase.Upgraded, null);
                return false;
            case LiveUpgradeAttemptOutcome.Refused:
                if ((await PreviewLiveAsync(s, ct).ConfigureAwait(false))?.NotSaved is not null) return true;
                // Kept serving, on the old build. A restart would cut off everything it holds: that is a question.
                await TakeBackAsync(s, ct).ConfigureAwait(false);
                s.Status(LiveUpgradePhase.Failed, attempt.Why);
                var impact = await ReadImpactAsync(s, live: false, ct).ConfigureAwait(false);
                await AskAsync(s, impact, attempt.Why ?? "it could not be upgraded live", liveOnly: false, ct).ConfigureAwait(false);
                return false;
            default:
                // Its own error path (the older-server notice with its reason) already told the user.
                s.Status(LiveUpgradePhase.Failed, attempt.Why);
                return false;
        }
    }

    /// <summary>
    /// "A working chat delays the upgrade until its turn ends, with only a status tag." The daemon holds the wait (an
    /// until-idle live plan, which waits out working and waiting chats as well as terminals); the tag says what it waits
    /// for and offers "Upgrade now". When it may go, what it would cut is read AGAIN: anything that appeared meanwhile
    /// and is a question (a chat that would start over, a terminal that cannot move) makes it one. After
    /// <see cref="LiveUpgradePolicy.DeferAskAfter"/> the daemon says the wait is overdue and the user is asked.
    /// </summary>
    private static async Task<bool> DeferAsync(AutoLiveUpgradeSteps s, UpgradeImpact impact,
        Func<TimeSpan, CancellationToken, Task<ShutdownNegotiation.IdleWaitOutcome>> wait, CancellationToken ct)
    {
        var chats = impact.ChatClasses?.Defers ?? 0;
        s.Log($"{s.Key}: {chats} chat(s) are mid-turn — the upgrade waits for their turns to end");
        s.Status(LiveUpgradePhase.Pending, PendingDetail(chats));
        ShutdownNegotiation.IdleWaitOutcome outcome;
        try { outcome = await wait(LiveUpgradePolicy.DeferAskAfter, ct).ConfigureAwait(false); }
        // Cancelled from the window (its Cancel takes the daemon's plan back and offers the server itself).
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { outcome = ShutdownNegotiation.IdleWaitOutcome.Abandoned; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            s.Log($"{s.Key}: waiting for the chats failed ({ex.GetType().Name})");
            outcome = ShutdownNegotiation.IdleWaitOutcome.Abandoned;
        }

        switch (outcome)
        {
            case ShutdownNegotiation.IdleWaitOutcome.Replace:
            {
                // The turns ended (or the user said Upgrade now). What would be cut now? A chat still working is one the
                // user chose to cut; anything else that would be a question is asked.
                var now = await PreviewLiveAsync(s, ct).ConfigureAwait(false);
                if (now?.NotSaved is not null) return true;
                if (now is { NoImpact: true } or { Defer: true })
                {
                    s.Log($"{s.Key}: the chats are done — upgrading the session server live");
                    return await UpgradeAsync(s, ct).ConfigureAwait(false);
                }
                await TakeBackAsync(s, ct).ConfigureAwait(false);
                s.Status(LiveUpgradePhase.Failed, null);
                await AskAsync(s, now, "something that would be cut off started while it waited", liveOnly: now?.Live == true, ct)
                    .ConfigureAwait(false);
                return false;
            }
            case ShutdownNegotiation.IdleWaitOutcome.Overdue:
            {
                await TakeBackAsync(s, ct).ConfigureAwait(false);
                s.Status(LiveUpgradePhase.Failed, null);
                var now = await ReadImpactAsync(s, live: true, ct).ConfigureAwait(false);
                var minutes = (int)LiveUpgradePolicy.DeferAskAfter.TotalMinutes;
                await AskAsync(s, now, $"it waited {minutes} minutes for working agent chats to finish their turns. " +
                    "A chat waiting for your answer would have to ask again", liveOnly: now?.Live == true, ct).ConfigureAwait(false);
                return false;
            }
            case ShutdownNegotiation.IdleWaitOutcome.Keep:
                // Someone took the plan back (bctl shutdown cancel, the window's Cancel): the server stays, offered.
                s.Status(LiveUpgradePhase.Failed, null);
                s.Later();
                return false;
            default:
                // The bridge broke: the daemon still holds the plan; the next connection's check starts over.
                s.Status(LiveUpgradePhase.Failed, null);
                return false;
        }
    }

    private static async Task TakeBackAsync(AutoLiveUpgradeSteps s, CancellationToken ct)
    {
        if (s.CancelPlan is not { } cancel) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await cancel(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            s.Log($"{s.Key}: taking back the waiting upgrade failed ({ex.GetType().Name})");
        }
    }

    /// <summary>The tag's detail while an upgrade waits: "waiting for 1 chat" / "waiting for 3 chats".</summary>
    internal static string PendingDetail(int chats) => chats == 1 ? "waiting for 1 chat" : $"waiting for {chats} chats";

    private static async Task<UpgradeImpact?> ReadImpactAsync(AutoLiveUpgradeSteps s, bool live, CancellationToken ct)
    {
        try { return UpgradeImpact.FromPreview(await s.Preview(live, ct).ConfigureAwait(false)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            s.Log($"{s.Key}: asking what an upgrade would cut off failed ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>The words of the question: what would be cut off, or — when the daemon could not say — that it is unknown.</summary>
    internal static IReadOnlyList<string> ImpactLines(UpgradeImpact? impact)
    {
        if (impact is null) return ["What is running there could not be read, so everything on it may restart"];
        var lines = impact.Phrases();
        return lines.Count > 0 ? lines : ["Nothing is running there that would stop"];
    }

    private static async Task AskAsync(AutoLiveUpgradeSteps s, UpgradeImpact? impact, string? detail, bool liveOnly, CancellationToken ct)
    {
        if (s.Kept())
        {
            s.Later();
            return;
        }
        var context = new ServerReplacementContext(s.ToVersion, s.FromVersion, ServerReplacementQuestion.UpgradeImpact, s.HostLabel,
            ImpactLines(impact), RecommendLater: impact?.RecommendLater ?? true, Detail: detail);
        ServerReplacementAnswer answer;
        try { answer = await s.Confirmer.AskReplaceAsync(s.Key, context, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { answer = ServerReplacementAnswer.Unanswered; }
        s.Log($"{s.Key}: asked whether to upgrade (would cut off: {string.Join("; ", context.Impact!)}) — {answer}");
        switch (answer)
        {
            case ServerReplacementAnswer.Approved or ServerReplacementAnswer.ReplaceAfterWarning:
                if (!s.Replace(ServerReplaceMode.Warned, liveOnly)) s.Later();
                break;
            case ServerReplacementAnswer.ReplaceWhenIdle:
                if (!s.Replace(ServerReplaceMode.WhenIdle, liveOnly)) s.Later();
                break;
            default:
                s.Later();
                break;
        }
    }
}
