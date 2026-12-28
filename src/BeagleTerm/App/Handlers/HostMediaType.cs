using System.Text.RegularExpressions;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The one reader of a content type a host's daemon named. It ends up in a response header the web view acts on, and
/// a host may be compromised, so the daemon's own string is never sent: only what this read from it.
/// </summary>
internal static partial class HostMediaType
{
    public const string Unknown = "application/octet-stream";
    private const string PlainText = "text/plain";

    // One type/subtype, at most a charset. A list, a line break, or a parameter that is anything else is not a type.
    [GeneratedRegex("""\A([a-z0-9][a-z0-9!#$&^_.+-]{0,126}/[a-z0-9][a-z0-9!#$&^_.+-]{0,126})(?:[ \t]*;[ \t]*charset="?[a-z0-9_.:-]{1,40}"?)?\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OneType();

    /// <summary><c>type/subtype</c>, lower case and without parameters; <see cref="Unknown"/> for anything malformed.</summary>
    public static string Read(string? named)
        => OneType().Match(named ?? "") is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : Unknown;

    /// <summary>
    /// The types that no engine runs script from, whatever the bytes are. An explicit list: a type that is not on it is not
    /// known to be inert. SVG is not (it is a document), nor is anything XML.
    /// </summary>
    private static readonly HashSet<string> InertTypes = new(StringComparer.Ordinal)
    {
        PlainText, Unknown, "application/pdf",
        "image/png", "image/apng", "image/jpeg", "image/gif", "image/bmp", "image/webp", "image/avif", "image/x-icon",
        "image/vnd.microsoft.icon", "image/tiff",
        "audio/mpeg", "audio/wav", "audio/x-wav", "audio/ogg", "audio/flac", "audio/aac", "audio/mp4", "audio/webm", "audio/x-ms-wma",
        "video/mp4", "video/webm", "video/ogg", "video/mpeg", "video/x-msvideo", "video/x-matroska", "video/quicktime", "video/x-ms-wmv",
        "font/woff", "font/woff2", "font/ttf", "font/otf",
    };

    /// <summary>The type to serve a host's file as where no policy can be sent with it: the listed type itself (<see cref="Unknown"/> for a malformed one), else plain text.</summary>
    public static string InertOrPlainText(string? named) => InertTypes.TryGetValue(Read(named), out var listed) ? listed : PlainText;
}
