using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Response to <c>filetree.list</c>: the enumerated entries (directories first, then files,
/// each alphabetical by name) and whether the entry cap was hit (<see cref="Truncated"/> =
/// true means the listing was cut short and is incomplete).
/// </summary>
public sealed record FileTreeListResponse(
    [property: JsonPropertyName("entries")] IReadOnlyList<FileTreeEntry> Entries,
    [property: JsonPropertyName("truncated")] bool Truncated);
