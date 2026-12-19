using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the agent-commands capability.</summary>
public static class AgentCommandCapabilityMethods
{
    /// <summary>
    /// The slash commands the agent CLI running in one terminal offers, read ON THE HOST the terminal runs on: the
    /// agent's common built-ins (a fixed table per agent kind), then the commands and skills its files on that host
    /// define (Claude Code: <c>~/.claude/commands</c>, <c>~/.claude/skills</c>, the project's <c>.claude/commands</c>
    /// and <c>.claude/skills</c>, installed plugins; Codex: <c>~/.codex/prompts</c>). Names and one-line descriptions
    /// only: nothing past a file's frontmatter <c>description</c> is read out. The agent and its directory are the
    /// daemon's own (the terminal's detected agent, the directory it runs in); the caller names only the terminal.
    /// </summary>
    public const string List = "agentcmd.list";
}

/// <summary>Request for <c>agentcmd.list</c>: the terminal (a daemon process id).</summary>
public sealed record AgentCommandListRequest(
    [property: JsonPropertyName("processId")] string ProcessId);

/// <summary>Where a command comes from.</summary>
public static class AgentCommandSources
{
    /// <summary>The agent's own built-in (the common table).</summary>
    public const string BuiltIn = "builtin";
    /// <summary>The user's: <c>~/.claude/commands</c>, <c>~/.claude/skills</c>, <c>~/.codex/prompts</c>.</summary>
    public const string User = "user";
    /// <summary>The project's: <c>.claude/commands</c> or <c>.claude/skills</c> in the terminal's directory or above it.</summary>
    public const string Project = "project";
    /// <summary>An installed plugin's command or skill, named <c>plugin:name</c>.</summary>
    public const string Plugin = "plugin";
}

/// <summary>One command: its name without the slash, a one-line description (null when its file gives none), and its source.</summary>
public sealed record AgentCommand(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("source")] string Source);

/// <summary>
/// Response to <c>agentcmd.list</c>. <see cref="Agent"/> is the agent the daemon found in the terminal (null: none,
/// and both lists are empty). <see cref="Common"/> is that agent's common built-ins in the table's order;
/// <see cref="Available"/> the commands its files define on this host, sorted by name, each once (a project's
/// command shadows the user's of the same name, as the agent itself resolves it). <see cref="Truncated"/> says a
/// bound was reached and the list is not every file.
/// </summary>
public sealed record AgentCommandListResponse(
    [property: JsonPropertyName("agent")] string? Agent,
    [property: JsonPropertyName("common")] IReadOnlyList<AgentCommand> Common,
    [property: JsonPropertyName("available")] IReadOnlyList<AgentCommand> Available,
    [property: JsonPropertyName("truncated")] bool Truncated = false);
