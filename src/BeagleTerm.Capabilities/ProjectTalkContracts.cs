using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// A talk with an AI about a project ("Plan work" on the project page): what the project's host can start one with, and one such
/// start with what the AI is told about the project. Both only read; the window opens the terminal or the chat.
/// </summary>
public static class ProjectTalkCapabilityMethods
{
    /// <summary><c>{project}</c>: <see cref="ProjectTalkOptions"/>. Asks no network.</summary>
    public const string Options = "project.talk.options";
    /// <summary><c>{project, way, agent, model?, effort?}</c>: <see cref="ProjectTalkLaunch"/>, or a refusal with its reason.</summary>
    public const string Launch = "project.talk.launch";
}

/// <summary>How the user talks with the program.</summary>
public static class ProjectTalkWays
{
    /// <summary>The program's own command line, in a terminal.</summary>
    public const string Terminal = "terminal";
    /// <summary>BeagleTerm's chat: <c>/claude</c> for Claude, <c>/acp</c> for the others.</summary>
    public const string Chat = "chat";
}

/// <summary>Why a talk was not started.</summary>
public static class ProjectTalkRefusals
{
    public const string BadRequest = "bad-request";
    /// <summary>The project has no folder on this host now.</summary>
    public const string NoFolder = "no-folder";
    public const string NotInstalled = "not-installed";
}

/// <param name="Folder">Where a talk starts; null when the project has no folder on this host now.</param>
public sealed record ProjectTalkOptions(
    [property: JsonPropertyName("folder")] string? Folder,
    [property: JsonPropertyName("agents")] IReadOnlyList<ProjectTalkAgent> Agents);

/// <summary>One program, in one way of talking with it.</summary>
/// <param name="Way">A <see cref="ProjectTalkWays"/>.</param>
/// <param name="Missing">Why it cannot be started here, for the user; null when it can.</param>
/// <param name="Models">What it takes, as far as this host knows; empty when it does not.</param>
/// <param name="EffortInModel">A model's name says the effort: one or the other is chosen.</param>
public sealed record ProjectTalkAgent(
    [property: JsonPropertyName("way")] string Way,
    [property: JsonPropertyName("agent")] string Agent,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("missing")] string? Missing,
    [property: JsonPropertyName("models")] IReadOnlyList<string> Models,
    [property: JsonPropertyName("efforts")] IReadOnlyList<string> Efforts,
    [property: JsonPropertyName("effortInModel")] bool EffortInModel = false);

/// <summary>What the window opens.</summary>
/// <param name="Kind"><c>pty</c>, <c>claude</c> or <c>acp</c>.</param>
/// <param name="Command">The program of a terminal, the agent of an <c>/acp</c> chat; null for <c>/claude</c>.</param>
/// <param name="Prompt">The first message of a chat. A terminal's is in <paramref name="Args"/>.</param>
/// <param name="Model">For an <c>/acp</c> chat, whose agent takes its model after it started; elsewhere in <paramref name="Args"/>.</param>
/// <param name="Name">What the terminal is called.</param>
public sealed record ProjectTalkLaunch(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("command")] string? Command,
    [property: JsonPropertyName("args")] IReadOnlyList<string> Args,
    [property: JsonPropertyName("prompt")] string? Prompt,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("effort")] string? Effort,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("name")] string Name);
