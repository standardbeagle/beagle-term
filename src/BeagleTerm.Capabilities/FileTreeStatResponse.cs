using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// Response to <c>filetree.stat</c>: <see cref="Found"/> is true with a populated
/// <see cref="Entry"/> when the path exists, or false with a null entry when it does not.
/// A missing path is not an error — it is a negative answer.
/// </summary>
public sealed record FileTreeStatResponse(
    [property: JsonPropertyName("entry")] FileTreeEntry? Entry,
    [property: JsonPropertyName("found")] bool Found);
