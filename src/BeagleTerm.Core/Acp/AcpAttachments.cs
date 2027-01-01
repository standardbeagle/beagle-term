using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.Acp;

/// <summary>A file the user attached, where BeagleTerm keeps it. <paramref name="Picture"/>: its bytes, when asked for and it is one.</summary>
public sealed record AcpAttachedFile(AcpPicture? Picture = null);

/// <summary>A picture an agent can be given in a prompt.</summary>
public sealed record AcpPicture(string MimeType, byte[] Bytes);

/// <summary>
/// The files a message names as attached (<c>messageWithFiles</c> in the window writes the list). The list is text anybody can
/// write, so a path in it counts only where the host says that the file lies in its own store of attached files.
/// </summary>
internal static partial class AcpAttachments
{
    /// <summary>The most one picture, and all of a prompt, may have. agy takes 20 MiB for one and 30 MiB for all, both in base64.</summary>
    public const int MaxPictureBytes = 10 * 1024 * 1024, MaxPromptBytes = 20 * 1024 * 1024;
    private const int MaxFiles = 32;

    public static IReadOnlyList<string> PathsIn(string message)
    {
        var list = message.LastIndexOf("Attached files:\n", StringComparison.Ordinal);
        return list < 0 ? [] : Line().Matches(message[list..]).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).Take(MaxFiles).ToList();
    }

    /// <summary>The agent announced that a prompt may have pictures (<c>promptCapabilities.image</c>).</summary>
    public static bool TakesPictures(JsonElement initialized)
        => initialized.ValueKind == JsonValueKind.Object
            && initialized.TryGetProperty("agentCapabilities", out var agent) && agent.ValueKind == JsonValueKind.Object
            && agent.TryGetProperty("promptCapabilities", out var prompt) && prompt.ValueKind == JsonValueKind.Object
            && prompt.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;

    /// <summary>What kind of picture the bytes are, by themselves: a name says nothing. Null for any other file.</summary>
    public static string? MimeTypeOf(ReadOnlySpan<byte> b)
        => b.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
            : b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
            : b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8) ? "image/gif"
            : b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..].StartsWith("WEBP"u8) ? "image/webp"
            : null;

    [GeneratedRegex("""^- (.+) \("[^"\n]*", [^()\n]+\)$""", RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex Line();
}
