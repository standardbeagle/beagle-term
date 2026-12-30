using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What the screen of an agent that has not begun waits for. Stored by name (<see cref="BacklogBegin"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogStartPage>))]
internal enum BacklogStartPage
{
    /// <summary>A page this build does not know: its last lines are quoted.</summary>
    Other,
    FirstRun,
    Trust,
    SignIn,
    Limit,
}

/// <param name="Text">The end of a sentence about the agent: "it asks whether …".</param>
internal sealed record BacklogStartScreen(BacklogStartPage Page, string Text)
{
    internal static BacklogStartScreen Read(string? screen) => new(BacklogStartPage.Other, "");
}
