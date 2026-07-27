using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Request for <c>filetree.watch</c> / <c>filetree.unwatch</c>: begin (or end) streaming
/// filesystem-change notifications for the directory at <see cref="Path"/>. Watches are keyed
/// per connection by (client, <see cref="SessionId"/>, normalized path) and torn down on
/// <c>filetree.unwatch</c> or when the client disconnects.
///
/// <see cref="SessionId"/> scopes the watch to the requesting session (the GUI's
/// sessionManagerId). Several sessions can share one bridge/connection (all local sessions do);
/// without it their watches on the same path would collide under a single (client, path) key and
/// their events could not be routed back to the right session.
/// </summary>
public sealed record FileTreeWatchRequest(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sessionId")] string? SessionId = null);
