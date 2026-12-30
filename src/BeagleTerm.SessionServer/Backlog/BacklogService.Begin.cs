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
internal sealed record BacklogBeginFacts(bool? Begun, BacklogStartScreen Screen);

/// <param name="StartedAt">When this start's terminal opened.</param>
/// <param name="Screen">What it waits for, while it is not begun.</param>
/// <param name="Told">The user was given the notice of this start.</param>
internal sealed record BacklogBegin(BacklogBeginStep Step, DateTime StartedAt, BacklogStartScreen? Screen = null, bool Told = false)
{
    /// <summary>How long an agent may take to report for the first time.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
}

internal sealed partial class BacklogService
{
    /// <summary>What is known of the beginning of an item's agent; null: its terminal is not here.</summary>
    public Func<BacklogItem, BacklogBeginFacts?> BeginOf { get; set; } = _ => null;

    /// <summary>Whether an item's agent will say when it begins. One that will not is never judged.</summary>
    public Func<BacklogItem, bool> TellsBeginning { get; set; } = _ => false;
}
