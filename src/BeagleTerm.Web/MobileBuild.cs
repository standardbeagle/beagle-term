using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.Web;

/// <summary>
/// Which build of the phone app this host serves, so an open page can tell it is behind and move on
/// (docs/design/web-client/DESIGN.md, "Updates").
///
/// <para>
/// The build id is the path of the entry script the served <c>mobile.html</c> loads (<c>/assets/mobile-&lt;hash&gt;.js</c>):
/// Vite names it by the content hash of the entry bundle, so it changes exactly when the page's code does, and the
/// page reads the same path off its own <c>&lt;script type="module"&gt;</c>. It is not a second notion of version:
/// it is the one the page's manual Refresh already compared (<c>app-update.ts</c>), now said by the host too.
/// <c>builtAt</c> is <c>mobile.html</c>'s write time, for display only.
/// </para>
/// <para>
/// Read from disk and remembered by the file's stamp and length, so a deploy that swaps the files under a running host
/// is seen at the next request without a restart. Served at <c>/m/version</c> and sent first on every device socket
/// (<c>web:hello</c>), so a reconnect — which every deploy causes — carries the answer with it.
/// </para>
/// </summary>
internal sealed partial class MobileBuild(string wwwroot)
{
    public const string Page = "mobile.html";
    public const string HelloType = "web:hello";

    public sealed record Info(string Build, DateTimeOffset BuiltAt);

    private readonly string _path = Path.Combine(wwwroot, Page);
    private readonly object _lock = new();
    private (DateTime Stamp, long Length, Info? Info)? _cached;

    /// <summary>The build served now, or null when there is no built page (a dev tree) or it names no entry script.</summary>
    public Info? Current()
    {
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists) return null;
            var stamp = file.LastWriteTimeUtc;
            var length = file.Length;
            lock (_lock)
            {
                if (_cached is { } c && c.Stamp == stamp && c.Length == length) return c.Info;
                var html = File.ReadAllText(_path);
                var entry = EntryOf(html);
                var info = entry is null ? null : new Info(entry, new DateTimeOffset(stamp, TimeSpan.Zero));
                _cached = (stamp, length, info);
                return info;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary><c>/m/version</c>'s body.</summary>
    public string VersionJson() => Current() is { } info
        ? JsonSerializer.Serialize(new { build = info.Build, builtAt = info.BuiltAt.ToString("O") })
        : JsonSerializer.Serialize(new { build = (string?)null, builtAt = (string?)null });

    /// <summary>The first frame on a device socket, or null when there is no build to name.</summary>
    public string? HelloFrame() => Current() is { } info
        ? JsonSerializer.Serialize(new { type = HelloType, payload = new { build = info.Build, builtAt = info.BuiltAt.ToString("O") } })
        : null;

    [GeneratedRegex(@"<script\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTag();

    [GeneratedRegex(@"\btype\s*=\s*[""']?module\b", RegexOptions.IgnoreCase)]
    private static partial Regex ModuleType();

    [GeneratedRegex(@"\bsrc\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex Src();

    /// <summary>
    /// The path the page's entry script resolves to, as the page computes it (<c>new URL(src, location).pathname</c> under
    /// <c>&lt;base href="/"&gt;</c>): <c>./assets/x.js</c> and <c>assets/x.js</c> are <c>/assets/x.js</c>.
    /// </summary>
    internal static string? EntryOf(string html)
    {
        foreach (Match tag in ScriptTag().Matches(html))
        {
            if (!ModuleType().IsMatch(tag.Value)) continue;
            var m = Src().Match(tag.Value);
            if (!m.Success) continue;
            var src = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            if (string.IsNullOrWhiteSpace(src)) continue;
            if (Uri.TryCreate(src, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https") return abs.AbsolutePath;
            var path = src.Split('?', '#')[0];
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[1..];
            if (!path.StartsWith('/')) path = "/" + path;
            return path;
        }
        return null;
    }
}
