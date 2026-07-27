using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// One filesystem change pushed to a watching client as a <c>filetree.event</c> JSON-RPC
/// notification. <see cref="ChangeType"/> is one of <c>created</c>, <c>changed</c>,
/// <c>deleted</c>, <c>renamed</c>, or <c>resync</c> (the watch's buffer overflowed and the
/// directory view should be re-listed); <see cref="Path"/> is the affected entry's full path
/// (the new path on a rename; the watched directory itself on a resync). <see cref="OldPath"/>
/// is populated only for renames (the prior path), null otherwise.
///
/// <see cref="SessionId"/> is the session that owns the watch (the GUI's sessionManagerId,
/// carried through <c>filetree.watch</c>). It is set by the server so the notification routes to
/// the correct session even when several sessions share one bridge/connection — otherwise
/// BridgeNotificationRouter would inject the first-wired session's id for all of them.
/// </summary>
public sealed record FileTreeEvent(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("changeType")] string ChangeType,
    [property: JsonPropertyName("oldPath")] string? OldPath = null,
    [property: JsonPropertyName("sessionId")] string? SessionId = null);
