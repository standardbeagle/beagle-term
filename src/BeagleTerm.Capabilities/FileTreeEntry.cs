using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// One node in a file-tree listing or stat result: a directory, file, or symlink on the
/// host's filesystem. <see cref="Kind"/> is the discriminator the GUI renders against;
/// <see cref="Mtime"/> is an ISO-8601 (round-trip "O") UTC timestamp, matching the rest of
/// the server's timestamp wire format.
/// </summary>
public sealed record FileTreeEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("mtime")] string Mtime);
