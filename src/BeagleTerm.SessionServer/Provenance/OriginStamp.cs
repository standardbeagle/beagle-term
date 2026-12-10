namespace BeagleTerm.SessionServer.Provenance;

/// <summary>
/// The origin every BeagleTerm terminal carries in its environment (docs/features/provenance.md): which host's
/// daemon started it and which of its terminals it is. A process started from a terminal inherits it, however
/// many shells, tools and runners lie between them, so <c>BEAGLE_ORIGIN</c> in a process's own environment (or an
/// ancestor's) names its source without a process walk that crosses a reparenting.
///
/// <para><b>tman labels.</b> The same origin goes into <c>TMAN_LABELS</c> as <c>origin=&lt;host&gt;/&lt;processId&gt;</c>, so
/// every <c>tman run</c> (and every fleet-run, which carries <c>TMAN_LABELS</c> to its runner) started from a terminal
/// is filed under the terminal with no effort from whoever started it. Only the terminal is named: an agent, a
/// project and a pane are not known when the terminal starts (an agent is started inside it later, a cd changes the
/// project), so <c>provenance.of</c> asks the owning daemon for them live. The keys fleet-run adds itself
/// (<c>btproc</c>, <c>session</c>, <c>agent</c>, <c>repo</c>, <c>kind</c>) are deliberately not used here: tman refuses
/// a key given twice in <c>TMAN_LABELS</c>.</para>
///
/// <para><b>It names a terminal, so it replaces what was inherited.</b> A <c>TMAN_LABELS</c> the daemon itself
/// inherited (from the ssh session that started it, say) describes that session, not this terminal: on 2026-12-06
/// such a value leaked from an ssh session into a host's systemd user manager and relabelled a service. Every
/// terminal therefore gets its own value, never the daemon's; services already unset it.</para>
/// </summary>
internal static class OriginStamp
{
    internal const string EnvVar = "BEAGLE_ORIGIN";
    internal const string LabelsEnvVar = "TMAN_LABELS";
    internal const string OriginLabel = "origin";
    internal const int MaxHostChars = 64;

    /// <summary>This host's name in an origin: the machine name, lower case, reduced to label-safe characters.</summary>
    internal static string HostId { get; } = CleanHost(Environment.MachineName);

    internal static string CleanHost(string? name)
    {
        var s = new string((name ?? "").ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_').ToArray());
        s = s.TrimStart('-', '.', '_');
        if (s.Length > MaxHostChars) s = s[..MaxHostChars];
        return s.Length == 0 ? "host" : s;
    }

    /// <summary><c>&lt;host&gt;/&lt;processId&gt;</c>.</summary>
    internal static string Origin(string processId) => HostId + "/" + processId;

    /// <summary>Stamps a terminal's environment. <paramref name="set"/> writes one variable.</summary>
    public static void Apply(Action<string, string> set, string processId)
    {
        if (!IsProcessId(processId)) return;
        var origin = Origin(processId);
        set(EnvVar, origin);
        set(LabelsEnvVar, OriginLabel + "=" + origin);
    }

    /// <summary>A daemon process id: what a terminal is named by (hex, as minted).</summary>
    internal static bool IsProcessId(string? s) =>
        s is { Length: > 0 and <= 64 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Reads <c>&lt;host&gt;/&lt;processId&gt;</c>; null for anything else.</summary>
    public static (string Host, string ProcessId)? Parse(string? origin)
    {
        if (string.IsNullOrEmpty(origin) || origin.Length > MaxHostChars + 65) return null;
        var i = origin.LastIndexOf('/');
        if (i <= 0 || i == origin.Length - 1) return null;
        var host = origin[..i];
        var pid = origin[(i + 1)..];
        return CleanHost(host) == host && IsProcessId(pid) ? (host, pid) : null;
    }

    /// <summary>Reads <c>TMAN_LABELS</c>-style text (<c>k=v,k=v</c>) into a map; the first of a repeated key wins.</summary>
    public static Dictionary<string, string> ParseLabels(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return map;
        foreach (var pair in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(64))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            map.TryAdd(pair[..eq], pair[(eq + 1)..]);
        }
        return map;
    }
}
