using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>Whether a started agent has begun its work, by its own report. Stored by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogBeginStep>))]
internal enum BacklogBeginStep
{
    /// <summary>Started; its first report is awaited.</summary>
    Awaited,
    /// <summary>It should have reported by now. Something on its screen waits for the user.</summary>
    NotBegun,
    /// <summary>It reported a turn or activity. This start is judged no more.</summary>
    Begun,
}

/// <summary>What the daemon knows of an agent's beginning (<c>ProcessRpcHandler.BacklogBeginOf</c>).</summary>
/// <param name="Begun">By its own report; null: it cannot be told now, which changes nothing.</param>
/// <param name="Reports">False: it works and no report of it comes, so this start is judged no more.</param>
internal sealed record BacklogBeginFacts(bool? Begun, BacklogStartScreen Screen, bool Reports = true);

/// <summary>
/// Whether the agent of an item's start has begun. Claude Code and Antigravity can stand at a page of their own before the first
/// turn (first run, trust, sign-in, a used-up limit), and look alive there. <see cref="Next"/> alone moves it.
/// </summary>
/// <param name="StartedAt">When this start's terminal opened.</param>
/// <param name="Screen">What it waits for, while it is not begun.</param>
/// <param name="Told">The user was given the notice of this start.</param>
internal sealed record BacklogBegin(BacklogBeginStep Step, DateTime StartedAt, BacklogStartScreen? Screen = null, bool Told = false)
{
    /// <summary>How long an agent may take to report for the first time.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    /// <summary>After a look at the agent. What an unknown page draws anew, a spinner say, is no other page.</summary>
    internal static BacklogBegin? Next(BacklogBegin? was, BacklogBeginFacts? facts, DateTime now) => (was, facts) switch
    {
        (null or { Step: BacklogBeginStep.Begun }, _) or (_, null) => was,
        (_, { Reports: false }) => null,
        (_, { Begun: null }) => was,
        (_, { Begun: true }) => was with { Step = BacklogBeginStep.Begun, Screen = null },
        ({ Step: BacklogBeginStep.Awaited }, _) when now - was.StartedAt < Limit => was,
        _ when was.Screen?.Page == facts.Screen.Page => was,
        _ => was with { Step = BacklogBeginStep.NotBegun, Screen = facts.Screen },
    };
}

internal sealed partial class BacklogService
{
    /// <summary>What is known of the beginning of an item's agent; null: its terminal is not here.</summary>
    public Func<BacklogItem, BacklogBeginFacts?> BeginOf { get; set; } = _ => null;

    /// <summary>Whether an item's agent will say when it begins. One that will not is never judged.</summary>
    public Func<BacklogItem, bool> TellsBeginning { get; set; } = _ => false;

    /// <summary>Looks at every agent that has not begun. Its facts are read outside <c>_gate</c>.</summary>
    private void LookAtBeginnings()
    {
        if (_displaced) return;
        foreach (var item in _store.List())
        {
            if (item is not { State: BacklogStates.Running, ProcessId: { } pid, Begin.Step: not BacklogBeginStep.Begun }) continue;
            BacklogBeginFacts? facts;
            try { facts = BeginOf(item); }
            catch (Exception ex)
            {
                ServerLog.Log($"backlog: whether {item.Id}'s agent has begun could not be read ({ex.GetType().Name})");
                continue;
            }
            var step = item.Begin!.Step;
            var after = Touch(item.Id, i => i.State == BacklogStates.Running && i.ProcessId == pid && BacklogBegin.Next(i.Begin, facts, Now) is var next && next != i.Begin
                ? i with { Begin = next } : i);
            if (after?.ProcessId != pid || after.Begin?.Step == step) continue;
            if (after.Begin is not { } begin) ServerLog.Log($"backlog: {item.Id}'s agent works and sends no reports; whether it began is not judged");
            else if (begin.Step == BacklogBeginStep.NotBegun) ServerLog.Log($"backlog: {item.Id}'s agent has not begun ({begin.Screen!.Page})");
            else if (step == BacklogBeginStep.NotBegun) ServerLog.Log($"backlog: {item.Id}'s agent has begun after all");
        }
    }

    /// <summary>
    /// The slot of an agent that has not begun: it keeps it, whatever its page looks like. Another agent would most likely stand at the same one.
    /// </summary>
    private static BacklogSlot? SlotNotBegun(BacklogItem item) => item.NotBegun is { } begin
        ? new BacklogSlot(BacklogSlotKind.Waiting, $"it has not begun, {begin.Screen!.Text}", begin.StartedAt, begin.StartedAt, Finished: false) : null;

    /// <summary>The notice about this start is kept with the posts.</summary>
    internal void BeginNoticeGiven(string id, string processId) =>
        Touch(id, i => i.ProcessId == processId && i.Begin is { Told: false } begin ? i with { Begin = begin with { Told = true } } : i);
}
