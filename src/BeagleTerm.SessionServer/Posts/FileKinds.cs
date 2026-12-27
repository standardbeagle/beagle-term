using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The kinds of file a question asks for (<c>question.files</c>): <c>.pdf</c>, <c>image/*</c> or <c>application/pdf</c>. The window checks
/// a file by the same rule before it is sent (<c>file-kinds.ts</c>); here it is checked for every window, also one that knows no kinds.
/// It helps the user to attach the right file. It proves nothing about what is in it.
/// </summary>
internal static partial class FileKinds
{
    internal const int MaxKinds = 16;

    [GeneratedRegex(@"^(\.[a-z0-9]{1,16}|[a-z]{1,32}/(\*|[a-z0-9][a-z0-9.+-]{0,99}))\z")]
    private static partial Regex Kind();

    /// <summary>The kinds asked for: empty for any file, null when no file is asked for or <paramref name="error"/> says what is wrong.</summary>
    internal static IReadOnlyList<string>? Parse(JsonElement question, out string? error)
    {
        error = null;
        if (!question.TryGetProperty("files", out var raw) || raw.ValueKind is JsonValueKind.Null or JsonValueKind.False) return null;
        if (raw.ValueKind == JsonValueKind.True) return [];
        var kinds = new List<string>();
        if (raw.ValueKind == JsonValueKind.Array && raw.GetArrayLength() <= MaxKinds)
        {
            foreach (var el in raw.EnumerateArray())
            {
                var kind = el.ValueKind == JsonValueKind.String ? el.GetString()!.ToLowerInvariant() : "";
                if (!Kind().IsMatch(kind)) { error = "question.files: a kind is like .pdf, image/* or application/pdf"; return null; }
                if (!kinds.Contains(kind)) kinds.Add(kind);
            }
            return kinds;
        }
        error = $"question.files is true, or a list of up to {MaxKinds} kinds like .pdf or image/*";
        return null;
    }

    /// <summary>
    /// Whether a file is of one of the kinds, by the name it is stored under: that has no leading dot (<c>PasteRpcHandler.SafeName</c>), so
    /// <c>env</c> is the <c>.env</c> that was asked for, and by its type as <c>PasteRpcHandler.CleanType</c> gives it. One whose type nobody
    /// told is not refused for its type.
    /// </summary>
    internal static bool Fit(IReadOnlyList<string> kinds, string name, string? type) => kinds.Count == 0 || kinds.Any(kind =>
        kind[0] == '.' ? name.EndsWith(kind, StringComparison.OrdinalIgnoreCase) || name.AsSpan().Equals(kind.AsSpan(1), StringComparison.OrdinalIgnoreCase)
        : string.IsNullOrEmpty(type) || (kind.EndsWith("/*", StringComparison.Ordinal)
            ? type.StartsWith(kind[..^1], StringComparison.OrdinalIgnoreCase)
            : type.Equals(kind, StringComparison.OrdinalIgnoreCase)));
}
