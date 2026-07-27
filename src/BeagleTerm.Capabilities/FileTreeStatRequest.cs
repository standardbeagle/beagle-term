using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Request for <c>filetree.stat</c>: describe the single filesystem entry at <see cref="Path"/>.
/// </summary>
public sealed record FileTreeStatRequest(
    [property: JsonPropertyName("path")] string Path);
