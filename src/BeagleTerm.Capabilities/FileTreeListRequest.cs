using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Request for <c>filetree.list</c>: enumerate the tree rooted at <see cref="Path"/> down to
/// <see cref="Depth"/> levels (default 1 = immediate children only).
/// </summary>
public sealed record FileTreeListRequest(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("depth")] int Depth = 1);
