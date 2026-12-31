using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>RPC methods of the <see cref="CapabilityIds.ClaudeConversations"/> capability.</summary>
public static class ClaudeConversationMethods
{
    /// <summary>One page of a project's Claude conversations, newest first.</summary>
    public const string List = "claudeconv.list";
    /// <summary>The last messages of one conversation.</summary>
    public const string Preview = "claudeconv.preview";
    /// <summary>Gives a conversation a name of the user's, or its own title back. Claude's file is not written.</summary>
    public const string Rename = "claudeconv.rename";
}

/// <summary>Where a conversation is now.</summary>
public static class ClaudeConversationStates
{
    /// <summary>Nothing runs it.</summary>
    public const string Closed = "closed";
    /// <summary>A chat has it.</summary>
    public const string Open = "open";
    /// <summary>A CLI in a terminal has it, or it is on its way there or back.</summary>
    public const string Terminal = "terminal";
    /// <summary>A finished thread whose CLI was stopped; its chat is still there.</summary>
    public const string Resting = "resting";
    /// <summary>A CLI is being started on it.</summary>
    public const string Starting = "starting";
}

/// <summary>Request for <c>claudeconv.list</c>.</summary>
/// <param name="Cwd">A folder of the project: its main checkout, any worktree of it, or a folder inside one.</param>
/// <param name="Query">Words that must all be in the title, the first message, the folder or the branch. Null: all.</param>
/// <param name="Cursor">The previous page's <see cref="ClaudeConversationPage.NextCursor"/>.</param>
/// <param name="Limit">Rows wanted; the host has its own limit.</param>
/// <param name="Here">Only those that go on in <paramref name="Cwd"/> itself, as Claude's own <c>--continue</c> looks for them.</param>
public sealed record ClaudeConversationListRequest(
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("query")] string? Query = null,
    [property: JsonPropertyName("cursor")] string? Cursor = null,
    [property: JsonPropertyName("limit")] int? Limit = null,
    [property: JsonPropertyName("here")] bool Here = false);

/// <summary>One conversation.</summary>
/// <param name="Id">The conversation's id, a UUID: what <c>--resume</c> takes.</param>
/// <param name="Title">The name the user gave it, else its title, else the user's first message.</param>
/// <param name="LastActivity">ISO 8601 UTC. The window writes it in the user's time zone and format.</param>
/// <param name="Cwd">The folder it works in.</param>
/// <param name="FolderExists">Whether <paramref name="Cwd"/> is still there.</param>
/// <param name="Branch">The branch it was last on. Null when it was not in git, or on none.</param>
/// <param name="State">One of <see cref="ClaudeConversationStates"/>.</param>
/// <param name="ProcessId">The chat or terminal that has it, when one does.</param>
/// <param name="ParentId">The conversation this thread was started from.</param>
/// <param name="Size">Bytes of its file, which holds what the tools answered too.</param>
/// <param name="Renamed">The title is a name the user gave it.</param>
public sealed record ClaudeConversation(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("lastActivity")] string LastActivity,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("folderExists")] bool FolderExists,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("processId")] string? ProcessId = null,
    [property: JsonPropertyName("parentId")] string? ParentId = null,
    [property: JsonPropertyName("size")] long Size = 0,
    [property: JsonPropertyName("renamed")] bool Renamed = false);

/// <summary>One page. <see cref="NextCursor"/> null: there are no more. A page of a search may be empty and still have one.</summary>
/// <param name="Project">The project's main folder, as this host spells it.</param>
public sealed record ClaudeConversationPage(
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("items")] IReadOnlyList<ClaudeConversation> Items,
    [property: JsonPropertyName("nextCursor")] string? NextCursor);

/// <summary>Request for <c>claudeconv.preview</c>.</summary>
public sealed record ClaudeConversationPreviewRequest([property: JsonPropertyName("id")] string Id);

/// <summary>What was said last in a conversation, oldest first. Long messages are cut.</summary>
/// <param name="Earlier">More was said before these.</param>
public sealed record ClaudeConversationPreview(
    [property: JsonPropertyName("items")] IReadOnlyList<ClaudeConversationSaid> Items,
    [property: JsonPropertyName("earlier")] bool Earlier);

/// <param name="Role"><c>user</c> or <c>assistant</c>.</param>
/// <param name="At">ISO 8601 UTC, when the file says it.</param>
public sealed record ClaudeConversationSaid(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("at")] string? At = null);

/// <summary>Request for <c>claudeconv.rename</c>.</summary>
/// <param name="Cwd">A folder of the project the conversation is listed in.</param>
/// <param name="Name">Null or blank: its own title again.</param>
public sealed record ClaudeConversationRenameRequest(
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name = null);

/// <summary>What the conversation is called now.</summary>
public sealed record ClaudeConversationRenamed(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("renamed")] bool Renamed);
